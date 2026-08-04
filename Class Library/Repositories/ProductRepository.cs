using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Masloohak.Core.DTOs.Products;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;
using Masloohak.Infrastructure.Utils;

namespace Masloohak.Infrastructure.Repositories
{
    public class ProductRepository : IProductRepository
    {
        private readonly MasloohakDbContext _context;

        public ProductRepository(MasloohakDbContext context)
        {
            _context = context;
        }

        public async Task<(IEnumerable<Product> Items, int TotalCount)> SearchAsync(
            string? query,
            int? categoryId,
            List<string>? brands,
            List<int>? storeIds,
            decimal? minPrice,
            decimal? maxPrice,
            int sortBy,
            int pageNumber,
            int pageSize)
        {
            var dbQuery = _context.Products
                .AsNoTracking()
                .Include(p => p.Category)
                .Include(p => p.StoreProducts)
                    .ThenInclude(sp => sp.Store)
                // Availability filter, applied at the IQueryable level (translates to SQL) and
                // BEFORE sorting/paging below, so unavailable products never consume a result slot
                // and are never ranked/counted in the first place.
                .Where(p => p.StoreProducts.Any(sp => sp.IsActive && sp.CurrentPrice > 0))
                .AsQueryable();

            if (categoryId.HasValue)
            {
                dbQuery = dbQuery.Where(p => p.CategoryId == categoryId.Value);
            }

            if (brands != null && brands.Any())
            {
                dbQuery = dbQuery.Where(p => p.Brand != null && brands.Contains(p.Brand));
            }

            if (storeIds != null && storeIds.Any())
            {
                dbQuery = dbQuery.Where(p => p.StoreProducts.Any(sp => storeIds.Contains(sp.StoreId) && sp.IsActive));
            }

            var trimmedQuery = query?.Trim() ?? string.Empty;
            var tokens = SearchTextHelper.Tokenize(trimmedQuery);

            if (tokens.Any())
            {
                foreach (var token in tokens)
                {
                    var t = token;
                    dbQuery = dbQuery.Where(p =>
                        (p.ModelNumber != null && p.ModelNumber.Contains(t)) ||
                        (p.Brand != null && p.Brand.Contains(t)) ||
                        p.ProductNameEn.Contains(t) ||
                        p.ProductNameAr.Contains(t)
                      
                    );
                }
            }

            if (minPrice.HasValue)
            {
                dbQuery = dbQuery.Where(p => p.StoreProducts.Where(sp => sp.IsActive).Min(sp => (decimal?)sp.CurrentPrice) >= minPrice.Value);
            }
            if (maxPrice.HasValue)
            {
                dbQuery = dbQuery.Where(p => p.StoreProducts.Where(sp => sp.IsActive).Min(sp => (decimal?)sp.CurrentPrice) <= maxPrice.Value);
            }

            int totalCount = await dbQuery.CountAsync();

            dbQuery = sortBy switch
            {
                1 => dbQuery
                        .OrderBy(p => p.StoreProducts.Where(sp => sp.IsActive).Min(sp => (decimal?)sp.CurrentPrice))
                        .ThenBy(p => p.ProductId),

                2 => dbQuery
                        .OrderByDescending(p => p.StoreProducts.Where(sp => sp.IsActive).Min(sp => (decimal?)sp.CurrentPrice))
                        .ThenBy(p => p.ProductId),

                3 => dbQuery
                        .OrderByDescending(p => p.ProductClicks.Count)
                        .ThenBy(p => p.ProductId),

                4 => dbQuery
                        .OrderByDescending(p => p.CreatedAt)
                        .ThenBy(p => p.ProductId),

                _ => dbQuery
                        .OrderByDescending(p => p.ProductNameEn.Contains(trimmedQuery) || p.ProductNameAr.Contains(trimmedQuery))
                        .ThenByDescending(p => p.ModelNumber != null && p.ModelNumber.Contains(trimmedQuery))
                        .ThenByDescending(p => p.Brand != null && p.Brand.Contains(trimmedQuery))
                        .ThenByDescending(p => p.ProductClicks.Count)
                        .ThenBy(p => p.ProductId)
            };

            var items = await dbQuery
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            return (items, totalCount);
        }

        public async Task<Product?> GetProductDetailsAsync(int productId)
        {
            // Unchanged: Product Details is a direct lookup by id, not a listing the user browses,
            // so it intentionally is NOT filtered by availability here (out of scope per the request).
            return await _context.Products
                .AsNoTracking()
                .Include(p => p.Category)
                .Include(p => p.StoreProducts.Where(sp => sp.IsActive))
                    .ThenInclude(sp => sp.Store)
                .FirstOrDefaultAsync(p => p.ProductId == productId);
        }

        public async Task<bool> ProductExistsAsync(int productId)
        {
            return await _context.Products.AsNoTracking().AnyAsync(p => p.ProductId == productId);
        }

        public async Task<StoreProduct?> GetStoreProductForPriceHistoryAsync(int productId, int storeId)
        {
            return await _context.StoreProducts
                .AsNoTracking()
                .FirstOrDefaultAsync(sp => sp.ProductId == productId && sp.StoreId == storeId);
        }

        public async Task<PriceHistoryStatsResult> GetPriceHistoryStatsAsync(int storeProductId, DateTime fromUtc)
        {
            var filtered = _context.PriceHistories
                .AsNoTracking()
                .Where(ph => ph.StoreProductId == storeProductId
                             && ph.RecordedAt != null
                             && ph.RecordedAt >= fromUtc);

            var hasAny = await filtered.AnyAsync();
            if (!hasAny)
            {
                return new PriceHistoryStatsResult
                {
                    Lowest = null,
                    Highest = null,
                    Average = null,
                    Points = new List<PriceHistory>()
                };
            }

            var lowest = await filtered.MinAsync(ph => ph.Price);
            var highest = await filtered.MaxAsync(ph => ph.Price);
            var average = await filtered.AverageAsync(ph => ph.Price);

            var points = await filtered
                .OrderBy(ph => ph.RecordedAt)
                .ToListAsync();

            return new PriceHistoryStatsResult
            {
                Lowest = lowest,
                Highest = highest,
                Average = average,
                Points = points
            };
        }

        public async Task<Dictionary<int, decimal>> GetAveragePricesByProductIdsAsync(IEnumerable<int> productIds)
        {
            var ids = productIds?.Distinct().ToList() ?? new List<int>();
            if (!ids.Any())
                return new Dictionary<int, decimal>();

            var averages = await _context.PriceHistories
                .AsNoTracking()
                .Where(ph => ids.Contains(ph.StoreProduct.ProductId))
                .GroupBy(ph => ph.StoreProduct.ProductId)
                .Select(g => new { ProductId = g.Key, AvgPrice = g.Average(ph => ph.Price) })
                .ToListAsync();

            return averages.ToDictionary(a => a.ProductId, a => a.AvgPrice);
        }

        public async Task RecordProductClickAsync(int productId)
        {
            var click = new ProductClick
            {
                ProductId = productId,
                ClickedAt = DateTime.UtcNow
            };
            await _context.ProductClicks.AddAsync(click);
            await _context.SaveChangesAsync();
        }

        public async Task LogSearchAsync(string query, int resultCount)
        {
            var log = new SearchLog
            {
                SearchQuery = query,
                ResultCount = resultCount,
                SearchedAt = DateTime.UtcNow
            };
            await _context.SearchLogs.AddAsync(log);
            await _context.SaveChangesAsync();
        }

        public async Task<IEnumerable<string>> GetAllBrandsAsync()
        {
            return await _context.Products
                .AsNoTracking()
                .Where(p => p.Brand != null)
                .Select(p => p.Brand!)
                .Distinct()
                .OrderBy(b => b)
                .ToListAsync();
        }

        public async Task<IEnumerable<Category>> GetAllCategoriesAsync()
        {
            return await _context.Categories
                .AsNoTracking()
                .OrderBy(c => c.Name)
                .ToListAsync();
        }

        public async Task<IEnumerable<Store>> GetAllStoresAsync()
        {
            return await _context.Stores
                .AsNoTracking()
                .OrderBy(s => s.StoreName)
                .ToListAsync();
        }

        public async Task<IEnumerable<Product>> GetAutocompleteCandidatesAsync(IEnumerable<string> tokens, int candidateCap = 100)
        {
            // Unchanged: autocomplete returns text suggestions (SearchSuggestionDto), not product
            // cards with a favorite heart / availability badge, so it is intentionally out of scope
            // here.
            var tokenList = (tokens ?? Enumerable.Empty<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToList();

            if (!tokenList.Any())
                return Enumerable.Empty<Product>();

            IQueryable<int>? idQuery = null;

            foreach (var token in tokenList)
            {
                var t = token;
                var branch = _context.Products
                    .AsNoTracking()
                    .Where(p =>
                        (p.Brand != null && p.Brand.Contains(t)) ||
                        (p.ModelNumber != null && p.ModelNumber.Contains(t)) ||
                        p.ProductNameEn.Contains(t) ||
                        p.ProductNameAr.Contains(t))
                    .Select(p => p.ProductId);

                idQuery = idQuery == null ? branch : idQuery.Union(branch);
            }

            var candidateIds = await idQuery!.Distinct().Take(candidateCap).ToListAsync();

            if (!candidateIds.Any())
                return Enumerable.Empty<Product>();

            return await _context.Products
                .AsNoTracking()
                .Include(p => p.Category)
                .Where(p => candidateIds.Contains(p.ProductId))
                .OrderBy(p => p.ProductId)
                .ToListAsync();
        }

        public async Task<Dictionary<int, int>> GetClickCountsByProductIdsAsync(IEnumerable<int> productIds)
        {
            var ids = productIds?.Distinct().ToList() ?? new List<int>();
            if (!ids.Any())
                return new Dictionary<int, int>();

            var counts = await _context.ProductClicks
                .AsNoTracking()
                .Where(c => ids.Contains(c.ProductId))
                .GroupBy(c => c.ProductId)
                .Select(g => new { ProductId = g.Key, Count = g.Count() })
                .ToListAsync();

            return counts.ToDictionary(c => c.ProductId, c => c.Count);
        }

        // ================================================================
        // Best Deals support (PERFORMANCE FIX - raw SQL).
        //
        // The previous LINQ version (correlated PriceHistory subqueries feeding a conditional
        // "previousPrice", then GroupBy(ProductId) + OrderBy().First()) could not be translated by
        // EF Core - it threw InvalidOperationException at CountAsync() rather than silently running
        // part of it client-side. Since the business rule genuinely needs SQL Server window-function
        // semantics (rank price-history rows per store offer, then rank offers per product), this is
        // implemented as raw, PARAMETERIZED SQL instead of LINQ:
        //
        //   PriceRank      - ROW_NUMBER() over each StoreProduct's PriceHistory, most recent first.
        //   OfferPrev      - joins Product/Store, pulls the two most recent history prices per offer.
        //   Drops          - resolves PreviousPrice (same rule as before: if the latest history point
        //                    already equals the live CurrentPrice, fall back to the point before it).
        //   Qualified      - keeps only real drops (previousPrice > currentPrice > 0) and computes
        //                    PriceDropAmount / PriceDropPercentage.
        //   BestPerProduct - ROW_NUMBER() over Qualified, partitioned by ProductId, ordered by
        //                    PriceDropPercentage desc, PriceDropAmount desc, StoreId asc - keeps
        //                    exactly one (the best) offer per product.
        //   Ranked         - BestPerProduct filtered to OfferRank = 1.
        //
        // The same CTE chain is issued twice in ONE batch/round trip: once for COUNT(*) (the total
        // number of qualifying products) and once for the actual page via
        // ORDER BY ... OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY. Both @Offset and
        // @PageSize are bound as typed ADO.NET parameters (never string-concatenated), so this is
        // not vulnerable to SQL injection.
        //
        // IMPORTANT - TABLE NAME FIX (verified against MasloohakDbContext.OnModelCreating):
        // OnModelCreating contains exactly ONE explicit table-name override:
        //     modelBuilder.Entity<PriceHistory>().ToTable("PriceHistory");
        // There is no ToTable(...) override for Product, StoreProduct, Store, or Category, so those
        // fall back to EF Core's default convention: table name = the DbSet property name declared
        // on the context, i.e. pluralized:
        //     DbSet<Product> Products             -> table [Products]
        //     DbSet<StoreProduct> StoreProducts   -> table [StoreProducts]
        //     DbSet<Store> Stores                 -> table [Stores]
        //     DbSet<PriceHistory> PriceHistories  -> would default to [PriceHistories], but is
        //                                            EXPLICITLY overridden to singular [PriceHistory]
        // PriceHistory is therefore the one deliberate exception, not the pattern. An earlier pass
        // of this file incorrectly singularized Product/StoreProduct/Store too (by pattern-matching
        // PriceHistory) and that caused a NEW runtime error: "Invalid object name 'StoreProduct'".
        // The raw SQL below has been corrected to match the DbContext exactly: Products,
        // StoreProducts, Stores (plural) and PriceHistory (singular, per the explicit ToTable call).
        // Column names (StoreProductId, ProductId, StoreId, CurrentPrice, IsActive, ImageUrl,
        // ProductNameEn/Ar, Brand, StoreName, LogoUrl, RecordedAt, Price) match the entity property
        // names exactly as scaffolded and have no column-level overrides in OnModelCreating, so those
        // were left unchanged.
        // ================================================================

        private const string BestDealsCte = @"
WITH PriceRank AS (
    SELECT
        StoreProductId,
        Price,
        ROW_NUMBER() OVER (PARTITION BY StoreProductId ORDER BY RecordedAt DESC) AS Rn
    FROM PriceHistory
    WHERE RecordedAt IS NOT NULL
),
OfferPrev AS (
    SELECT
        sp.StoreProductId,
        sp.ProductId,
        sp.StoreId,
        sp.CurrentPrice,
        sp.ImageUrl,
        p.ProductNameEn,
        p.ProductNameAr,
        p.Brand,
        st.StoreName,
        st.LogoUrl AS StoreLogoUrl,
        r1.Price AS MostRecentPrice,
        r2.Price AS SecondRecentPrice
    FROM StoreProducts sp
    INNER JOIN Products p ON p.ProductId = sp.ProductId
    INNER JOIN Stores st ON st.StoreId = sp.StoreId
    INNER JOIN PriceRank r1 ON r1.StoreProductId = sp.StoreProductId AND r1.Rn = 1
    LEFT JOIN PriceRank r2 ON r2.StoreProductId = sp.StoreProductId AND r2.Rn = 2
    WHERE sp.IsActive = 1 AND sp.CurrentPrice > 0
),
Drops AS (
    SELECT
        *,
        CASE WHEN MostRecentPrice = CurrentPrice THEN SecondRecentPrice ELSE MostRecentPrice END AS PreviousPrice
    FROM OfferPrev
),
Qualified AS (
    SELECT
        *,
        (PreviousPrice - CurrentPrice) AS PriceDropAmount,
        CAST(ROUND(((PreviousPrice - CurrentPrice) / PreviousPrice) * 100.0, 2) AS DECIMAL(18,2)) AS PriceDropPercentage
    FROM Drops
    WHERE PreviousPrice IS NOT NULL AND PreviousPrice > CurrentPrice
),
BestPerProduct AS (
    SELECT
        *,
        ROW_NUMBER() OVER (
            PARTITION BY ProductId
            ORDER BY PriceDropPercentage DESC, PriceDropAmount DESC, StoreId ASC
        ) AS OfferRank
    FROM Qualified
),
Ranked AS (
    SELECT * FROM BestPerProduct WHERE OfferRank = 1
)
";

        // Two full statements in one batch: first result set = total count, second = the page.
        // The CTE has to be repeated before each SELECT (SQL Server scopes a WITH clause to the
        // single statement that follows it), but both run in a single round trip.
        private const string BestDealsCountAndPageSql =
            ";" + BestDealsCte + @"
SELECT COUNT(*) AS TotalCount FROM Ranked;
;" + BestDealsCte + @"
SELECT
    StoreProductId, ProductId, ProductNameEn, ProductNameAr, Brand, ImageUrl,
    CurrentPrice, PreviousPrice, PriceDropAmount, PriceDropPercentage,
    StoreId, StoreName, StoreLogoUrl
FROM Ranked
ORDER BY PriceDropPercentage DESC, PriceDropAmount DESC, ProductId ASC
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
";

        public async Task<(IEnumerable<BestDealRankedCandidateDto> Items, int TotalCount)> GetRankedBestDealsPageAsync(
            int pageNumber, int pageSize)
        {
            if (pageNumber < 1) pageNumber = 1;
            if (pageSize < 1) pageSize = 12;
            var offset = (pageNumber - 1) * pageSize;

            var items = new List<BestDealRankedCandidateDto>();
            var totalCount = 0;

            // Reuses the same underlying connection EF Core already manages for this DbContext -
            // no new connection string/config needed, and this participates in any ambient
            // transaction the same way EF Core commands would.
            var connection = _context.Database.GetDbConnection();
            var wasOpen = connection.State == ConnectionState.Open;
            if (!wasOpen)
                await connection.OpenAsync();

            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = BestDealsCountAndPageSql;
                command.CommandType = CommandType.Text;

                // Bound, typed parameters - pageNumber/pageSize are never concatenated into the SQL
                // text, so this is not vulnerable to SQL injection.
                var offsetParam = command.CreateParameter();
                offsetParam.ParameterName = "@Offset";
                offsetParam.DbType = DbType.Int32;
                offsetParam.Value = offset;
                command.Parameters.Add(offsetParam);

                var pageSizeParam = command.CreateParameter();
                pageSizeParam.ParameterName = "@PageSize";
                pageSizeParam.DbType = DbType.Int32;
                pageSizeParam.Value = pageSize;
                command.Parameters.Add(pageSizeParam);

                using var reader = await command.ExecuteReaderAsync();

                // First result set: total qualifying deal count (computed from the SAME ranked/
                // filtered CTE chain, not the raw catalog).
                if (await reader.ReadAsync())
                {
                    totalCount = reader.GetInt32(reader.GetOrdinal("TotalCount"));
                }

                // Second result set: the actual page of ranked deals - only pageSize rows.
                await reader.NextResultAsync();
                while (await reader.ReadAsync())
                {
                    items.Add(new BestDealRankedCandidateDto
                    {
                        StoreProductId = reader.GetInt32(reader.GetOrdinal("StoreProductId")),
                        ProductId = reader.GetInt32(reader.GetOrdinal("ProductId")),
                        ProductNameEn = reader.GetString(reader.GetOrdinal("ProductNameEn")),
                        ProductNameAr = reader.GetString(reader.GetOrdinal("ProductNameAr")),
                        Brand = reader.IsDBNull(reader.GetOrdinal("Brand")) ? null : reader.GetString(reader.GetOrdinal("Brand")),
                        ImageUrl = reader.IsDBNull(reader.GetOrdinal("ImageUrl")) ? null : reader.GetString(reader.GetOrdinal("ImageUrl")),
                        CurrentPrice = reader.GetDecimal(reader.GetOrdinal("CurrentPrice")),
                        PreviousPrice = reader.GetDecimal(reader.GetOrdinal("PreviousPrice")),
                        PriceDropAmount = reader.GetDecimal(reader.GetOrdinal("PriceDropAmount")),
                        PriceDropPercentage = reader.GetDecimal(reader.GetOrdinal("PriceDropPercentage")),
                        StoreId = reader.GetInt32(reader.GetOrdinal("StoreId")),
                        StoreName = reader.GetString(reader.GetOrdinal("StoreName")),
                        StoreLogoUrl = reader.IsDBNull(reader.GetOrdinal("StoreLogoUrl")) ? null : reader.GetString(reader.GetOrdinal("StoreLogoUrl"))
                    });
                }
            }
            finally
            {
                if (!wasOpen)
                    await connection.CloseAsync();
            }

            return (items, totalCount);
        }

        public async Task<Dictionary<int, (decimal? Lowest, decimal? Highest, decimal? Average)>> GetHistoricalPriceStatsForStoreProductsAsync(
            IEnumerable<int> storeProductIds)
        {
            var ids = storeProductIds?.Distinct().ToList() ?? new List<int>();
            if (!ids.Any())
                return new Dictionary<int, (decimal?, decimal?, decimal?)>();

            // Intended to be called only on an already-limited/paged result set - one batch aggregate
            // query, not one per product.
            var stats = await _context.PriceHistories
                .AsNoTracking()
                .Where(ph => ids.Contains(ph.StoreProductId) && ph.RecordedAt != null)
                .GroupBy(ph => ph.StoreProductId)
                .Select(g => new
                {
                    StoreProductId = g.Key,
                    Lowest = g.Min(x => x.Price),
                    Highest = g.Max(x => x.Price),
                    Average = g.Average(x => x.Price)
                })
                .ToListAsync();

            return stats.ToDictionary(
                s => s.StoreProductId,
                s => ((decimal?)s.Lowest, (decimal?)s.Highest, (decimal?)s.Average));
        }

        // ================================================================
        // Product Features support.
        // ================================================================

        public async Task<Product?> GetProductForFeaturesAsync(int productId)
        {
            // Projects only the scalar columns the feature parser needs - no StoreProducts, no
            // Category, no PriceHistory - per the Features API performance requirement.
            return await _context.Products
                .AsNoTracking()
                .Where(p => p.ProductId == productId)
                .Select(p => new Product
                {
                    ProductId = p.ProductId,
                    Brand = p.Brand,
                    ModelNumber = p.ModelNumber,
                    ProductNameEn = p.ProductNameEn,
                    ProductNameAr = p.ProductNameAr,
                    FeatureEn = p.FeatureEn,
                    FeatureAr = p.FeatureAr
                })
                .FirstOrDefaultAsync();
        }

        // ================================================================
        // Popular Products support.
        // ================================================================

        public async Task<IEnumerable<PopularProductCandidateDto>> GetActiveProductCandidatesForPopularAsync()
        {
            // PERFORMANCE: single grouped query. Availability filter (IsActive && CurrentPrice > 0)
            // applied before grouping, at the SQL level, so unavailable offers never reach the
            // candidate set. The nested GroupBy + OrderBy + Select + First() here IS translated
            // successfully by EF Core (unlike the Best Deals case above) because it has no
            // correlated-subquery/conditional-column dependency feeding the GroupBy key or the
            // ORDER BY inside it - it fetches, per eligible product, its cheapest active offer
            // (price/image/store/logo) plus its click count and store count, all in ONE round trip.
            var rows = await _context.StoreProducts
                .AsNoTracking()
                .Where(sp => sp.IsActive && sp.CurrentPrice > 0)
                .GroupBy(sp => sp.ProductId)
                .Select(g => new
                {
                    ProductId = g.Key,
                    AvailableStoresCount = g.Select(x => x.StoreId).Distinct().Count(),
                    Cheapest = g.OrderBy(x => x.CurrentPrice)
                                .Select(x => new
                                {
                                    x.CurrentPrice,
                                    x.ImageUrl,
                                    x.StoreId,
                                    StoreName = x.Store.StoreName,
                                    StoreLogoUrl = x.Store.LogoUrl,
                                    ProductNameEn = x.Product.ProductNameEn,
                                    ProductNameAr = x.Product.ProductNameAr,
                                    Brand = x.Product.Brand,
                                    ClickCount = x.Product.ProductClicks.Count
                                })
                                .First()
                })
                .ToListAsync();

            return rows.Select(r => new PopularProductCandidateDto
            {
                ProductId = r.ProductId,
                ProductNameEn = r.Cheapest.ProductNameEn,
                ProductNameAr = r.Cheapest.ProductNameAr,
                Brand = r.Cheapest.Brand,
                ImageUrl = r.Cheapest.ImageUrl,
                CurrentPrice = r.Cheapest.CurrentPrice,
                AvailableStoresCount = r.AvailableStoresCount,
                StoreId = r.Cheapest.StoreId,
                StoreName = r.Cheapest.StoreName,
                StoreLogoUrl = r.Cheapest.StoreLogoUrl,
                ClickCount = r.Cheapest.ClickCount
            }).ToList();
        }

        public async Task<Dictionary<string, int>> GetSearchCountsByBrandAsync()
        {
            var brands = await _context.Products
                .AsNoTracking()
                .Where(p => p.Brand != null && p.Brand != string.Empty)
                .Select(p => p.Brand!)
                .Distinct()
                .ToListAsync();

            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (!brands.Any())
                return result;

            // 90-day lookback window - only recent search activity feeds the Popular ranking, so an
            // old spike doesn't permanently inflate a brand's score.
            //
            // NOTE (see ProductService caching): SearchLogs stores free-text queries, not a
            // ProductId, so there is no clean SQL join between "a brand" and "a search". We pull the
            // (bounded, 90-day) set of search query strings once here and match brands against them
            // in memory, rather than issuing one LIKE query per brand against SearchLogs. This
            // method is intentionally NOT called per-request - the caller (ProductService) caches
            // the result on a timer, so this relatively heavier pass runs occasionally, not on every
            // homepage load.
            var lookbackStartUtc = DateTime.UtcNow.AddDays(-90);

            var searchQueries = await _context.SearchLogs
                .AsNoTracking()
                .Where(sl => sl.SearchedAt >= lookbackStartUtc)
                .Select(sl => sl.SearchQuery)
                .ToListAsync();

            foreach (var brand in brands)
            {
                var trimmedBrand = brand.Trim();
                if (trimmedBrand.Length == 0)
                    continue;

                var matchCount = searchQueries.Count(q =>
                    !string.IsNullOrWhiteSpace(q) &&
                    q.IndexOf(trimmedBrand, StringComparison.OrdinalIgnoreCase) >= 0);

                result[trimmedBrand] = matchCount;
            }

            return result;
        }
    }
}