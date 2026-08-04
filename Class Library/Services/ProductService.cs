using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Masloohak.Core.DTOs.Common;
using Masloohak.Core.DTOs.Products;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Utils;

namespace Masloohak.Infrastructure.Services
{
    public class ProductService : IProductService
    {
        private readonly IProductRepository _productRepository;

        // Used to batch-compute IsFavourite for a page/list of products in a single query,
        // instead of the frontend calling GET /api/favorites/check/{productId} once per card.
        private readonly IUserFavoriteRepository _favoriteRepository;

        // Used to cache the (relatively expensive) brand <-> search-activity association so it is
        // computed on a timer instead of on every Popular Products request.
        private readonly IMemoryCache _cache;

        private const string Currency = "SAR";

        private static readonly HashSet<string> ValidRanges = new(StringComparer.OrdinalIgnoreCase)
        {
            "30d", "3m", "6m", "1y"
        };

        private const string DefaultRange = "3m";

        public ProductService(IProductRepository productRepository, IUserFavoriteRepository favoriteRepository, IMemoryCache cache)
        {
            _productRepository = productRepository;
            _favoriteRepository = favoriteRepository;
            _cache = cache;
        }

        public async Task<PagedResponse<ProductCardResponseDto>> SearchProductsAsync(ProductSearchRequestDto request, string lang = "en", string? currentUserId = null)
        {
            // NOTE: availability filtering (StoreProducts.Any(IsActive && CurrentPrice > 0)) happens
            // inside ProductRepository.SearchAsync at the IQueryable/SQL level, before sorting/paging
            // - see ProductRepository.cs. Unchanged/out of scope for this request.
            var (products, totalCount) = await _productRepository.SearchAsync(
                request.Query,
                request.CategoryId,
                request.Brands,
                request.StoreIds,
                request.MinPrice,
                request.MaxPrice,
                (int)request.SortBy,
                request.PageNumber,
                request.PageSize
            );

            if (!string.IsNullOrWhiteSpace(request.Query))
            {
                await _productRepository.LogSearchAsync(request.Query, totalCount);
            }

            var productList = products.ToList();

            var avgPricesByProductId = await _productRepository.GetAveragePricesByProductIdsAsync(
                productList.Select(p => p.ProductId));

            var favoritedProductIds = await _favoriteRepository.GetFavoritedProductIdsAsync(
                currentUserId, productList.Select(p => p.ProductId));

            var items = new List<ProductCardResponseDto>();

            foreach (var p in productList)
            {
                var activeStoreProducts = p.StoreProducts.Where(sp => sp.IsActive && sp.CurrentPrice > 0).ToList();
                var lowestStoreProduct = activeStoreProducts.OrderBy(sp => sp.CurrentPrice).FirstOrDefault();

                decimal lowestPrice = lowestStoreProduct?.CurrentPrice ?? 0;
                int storeCount = activeStoreProducts.Select(sp => sp.StoreId).Distinct().Count();
                string? imageUrl = lowestStoreProduct?.ImageUrl;

                decimal avgPrice = avgPricesByProductId.TryGetValue(p.ProductId, out var avg) ? avg : lowestPrice;

                decimal? discountPercentage = null;
                decimal? moneySaved = null;

                if (avgPrice > lowestPrice && avgPrice > 0)
                {
                    moneySaved = Math.Round(avgPrice - lowestPrice, 2);
                    discountPercentage = Math.Round((moneySaved.Value / avgPrice) * 100, 1);
                }

                string recommendationStatus = "Good Deal";
                if (activeStoreProducts.Count > 1)
                {
                    if (lowestPrice <= avgPrice * 0.9m || (discountPercentage.HasValue && discountPercentage.Value >= 5))
                        recommendationStatus = "Best Price";
                    else if (lowestPrice >= avgPrice * 1.15m)
                        recommendationStatus = "Price High";
                }
                else if (activeStoreProducts.Count == 1)
                {
                    recommendationStatus = "Best Price";
                }

                items.Add(new ProductCardResponseDto
                {
                    ProductId = p.ProductId,
                    ProductName = lang.ToLower() == "ar" ? p.ProductNameAr : p.ProductNameEn,
                    Brand = p.Brand,
                    ImageUrl = imageUrl,
                    LowestPrice = lowestPrice,
                    AvailableStoresCount = storeCount,
                    RecommendationStatus = recommendationStatus,
                    StoreName = lowestStoreProduct?.Store?.StoreName,
                    StoreLogo = lowestStoreProduct?.Store?.LogoUrl,
                    DiscountPercentage = discountPercentage,
                    MoneySavedAmount = moneySaved,
                    IsFavourite = favoritedProductIds.Contains(p.ProductId)
                });
            }

            return new PagedResponse<ProductCardResponseDto>
            {
                Items = items,
                TotalCount = totalCount,
                Page = request.PageNumber,
                PageSize = request.PageSize
            };
        }

        public async Task<ProductDetailsResponseDto?> GetProductDetailsAsync(int productId, string lang = "en")
        {
            // Unchanged - Product Details keeps using GET /api/favorites/check/{productId}.
            var p = await _productRepository.GetProductDetailsAsync(productId);
            if (p == null) return null;

            var activeStoreProducts = p.StoreProducts.Where(sp => sp.IsActive && sp.CurrentPrice > 0)
                                                     .OrderBy(sp => sp.CurrentPrice)
                                                     .ToList();

            var cheapestStoreProduct = activeStoreProducts.FirstOrDefault();
            decimal lowestPrice = cheapestStoreProduct?.CurrentPrice ?? 0;
            int storeCount = activeStoreProducts.Select(sp => sp.StoreId).Distinct().Count();
            string? mainImageUrl = cheapestStoreProduct?.ImageUrl;

            string recommendationStatus = "Good Deal";
            if (activeStoreProducts.Count > 1)
            {
                var avgPrice = activeStoreProducts.Average(sp => sp.CurrentPrice);
                if (lowestPrice <= avgPrice * 0.9m) recommendationStatus = "Best Price";
                else if (lowestPrice >= avgPrice * 1.15m) recommendationStatus = "Price High";
            }
            else if (activeStoreProducts.Count == 1)
            {
                recommendationStatus = "Best Price";
            }

            CheapestStoreSummaryDto? cheapestStoreSummary = null;
            if (cheapestStoreProduct != null)
            {
                cheapestStoreSummary = new CheapestStoreSummaryDto
                {
                    StoreName = cheapestStoreProduct.Store?.StoreName ?? string.Empty,
                    StoreLogo = cheapestStoreProduct.Store?.LogoUrl ?? string.Empty,
                    CurrentPrice = cheapestStoreProduct.CurrentPrice,
                    OriginalUrl = cheapestStoreProduct.OriginalUrl ?? string.Empty,
                    AffiliateUrl = !string.IsNullOrEmpty(cheapestStoreProduct.AffiliateUrl) ? cheapestStoreProduct.AffiliateUrl : (cheapestStoreProduct.OriginalUrl ?? string.Empty)
                };
            }

            var storeOffers = activeStoreProducts.Select(sp => new StoreOfferDetailDto
            {
                StoreProductId = sp.StoreProductId,
                StoreId = sp.StoreId,
                StoreName = sp.Store?.StoreName ?? string.Empty,
                StoreLogo = sp.Store?.LogoUrl ?? string.Empty,
                ImageUrl = sp.ImageUrl,
                CurrentPrice = sp.CurrentPrice,
                OriginalUrl = sp.OriginalUrl ?? string.Empty,
                AffiliateUrl = !string.IsNullOrEmpty(sp.AffiliateUrl) ? sp.AffiliateUrl : (sp.OriginalUrl ?? string.Empty),
                LastUpdated = sp.LastUpdatedAt ?? sp.LastPriceCheck,
                DifferenceFromCheapest = sp.CurrentPrice - lowestPrice
            }).ToList();

            var featuresDict = new Dictionary<string, string>
            {
                { "Brand", p.Brand ?? "N/A" },
                { "Model Number", p.ModelNumber ?? "N/A" },
                { "Category", p.Category?.Name ?? "N/A" },
                { "Feature (EN)", p.FeatureEn ?? "N/A" },
                { "Feature (AR)", p.FeatureAr ?? "N/A" }
            };

            return new ProductDetailsResponseDto
            {
                ProductId = p.ProductId,
                ProductName = lang.ToLower() == "ar" ? p.ProductNameAr : p.ProductNameEn,
                Brand = p.Brand,
                ModelNumber = p.ModelNumber,
                CategoryName = p.Category?.Name ?? string.Empty,
                FeatureEn = p.FeatureEn,
                FeatureAr = p.FeatureAr,
                ImageUrl = mainImageUrl,
                LowestPrice = lowestPrice,
                AvailableStoresCount = storeCount,
                RecommendationStatus = recommendationStatus,
                CheapestStore = cheapestStoreSummary,
                StoreOffers = storeOffers,
                Features = featuresDict
            };
        }

        // ================================================================
        // Popular Products.
        //
        // CHANGED: PopularScore now uses a log-dampened click term instead of a raw linear one, so a
        // handful of extra clicks on an already-popular product doesn't keep dominating the ranking
        // forever:
        //
        //   PopularScore = log(1 + ClickCount) * PopularClickWeight
        //                + BrandSearchCount(last 90 days) * PopularSearchWeight
        //
        // - ClickCount: aggregated per product at the SQL level (see repository).
        // - BrandSearchCount: how many SearchLogs in the last 90 days mention this product's Brand
        //   (SearchLogs has no ProductId column, so Brand is the association point per the approved
        //   design). The brand -> count map is expensive to (re)compute (it scans SearchLogs text),
        //   so it is cached and only refreshed every BrandSearchCountsCacheDuration - never
        //   recomputed on every homepage request. This ranking logic is unchanged in structure from
        //   before - only the click term and the search lookback window changed - and it still only
        //   ever operates on the lightweight, single-query candidate projection from
        //   GetActiveProductCandidatesForPopularAsync, never a full Product/StoreProducts/Store
        //   entity graph.
        // ================================================================
        private const double PopularClickWeight = 0.60;
        private const double PopularSearchWeight = 0.40;

        // Cache key bumped to v2 since the underlying data (90-day window) and formula changed -
        // avoids serving a stale v1-shaped cache entry immediately after deploy.
        private const string BrandSearchCountsCacheKey = "ProductService:BrandSearchCounts:v2";
        private static readonly TimeSpan BrandSearchCountsCacheDuration = TimeSpan.FromMinutes(15);

        public async Task<IEnumerable<ProductCardResponseDto>> GetPopularProductsAsync(
            int? count = null, string lang = "en", string? currentUserId = null,
            int? pageNumber = null, int? pageSize = null)
        {
            // PERFORMANCE: lightweight, single-query candidate projection (see
            // ProductRepository.GetActiveProductCandidatesForPopularAsync) instead of loading the
            // full Product -> StoreProducts -> Store entity graph for the entire catalog just to
            // pick the top N.
            var candidates = (await _productRepository.GetActiveProductCandidatesForPopularAsync()).ToList();
            if (!candidates.Any())
                return Enumerable.Empty<ProductCardResponseDto>();

            var brandSearchCounts = await GetCachedBrandSearchCountsAsync();

            var scored = candidates
                .Select(c => new
                {
                    Candidate = c,
                    PopularScore = (Math.Log(1 + c.ClickCount) * PopularClickWeight)
                                 + (GetBrandSearchScore(c.Brand, brandSearchCounts) * PopularSearchWeight)
                })
                .OrderByDescending(x => x.PopularScore)
                .ThenBy(x => x.Candidate.ProductId) // deterministic tiebreaker
                .ToList();

            List<PopularProductCandidateDto> pageItems;

            if (pageNumber.HasValue && pageSize.HasValue && pageSize.Value > 0)
            {
                var skip = (Math.Max(pageNumber.Value, 1) - 1) * pageSize.Value;
                pageItems = scored.Skip(skip).Take(pageSize.Value).Select(x => x.Candidate).ToList();
            }
            else if (count.HasValue && count.Value > 0)
            {
                pageItems = scored.Take(count.Value).Select(x => x.Candidate).ToList();
            }
            else
            {
                pageItems = scored.Select(x => x.Candidate).ToList();
            }

            // Batch favorite lookup, only for the final (already-paged) result set.
            var favoritedProductIds = await _favoriteRepository.GetFavoritedProductIdsAsync(
                currentUserId, pageItems.Select(x => x.ProductId));

            bool isAr = lang.ToLower() == "ar";

            return pageItems.Select(c => new ProductCardResponseDto
            {
                ProductId = c.ProductId,
                ProductName = isAr ? c.ProductNameAr : c.ProductNameEn,
                Brand = c.Brand,
                ImageUrl = c.ImageUrl,
                LowestPrice = c.CurrentPrice,
                AvailableStoresCount = c.AvailableStoresCount,
                RecommendationStatus = "Best Price",
                StoreName = c.StoreName,
                StoreLogo = c.StoreLogoUrl,
                IsFavourite = favoritedProductIds.Contains(c.ProductId)
            }).ToList();
        }

        private async Task<Dictionary<string, int>> GetCachedBrandSearchCountsAsync()
        {
            if (_cache.TryGetValue(BrandSearchCountsCacheKey, out Dictionary<string, int>? cached) && cached != null)
                return cached;

            var counts = await _productRepository.GetSearchCountsByBrandAsync();
            _cache.Set(BrandSearchCountsCacheKey, counts, BrandSearchCountsCacheDuration);
            return counts;
        }

        private static double GetBrandSearchScore(string? brand, Dictionary<string, int> brandSearchCounts)
        {
            if (string.IsNullOrWhiteSpace(brand))
                return 0;

            return brandSearchCounts.TryGetValue(brand.Trim(), out var searchCount) ? searchCount : 0;
        }

        public async Task<PriceHistoryResult> GetPriceHistoryAsync(int productId, int storeId, string range)
        {
            var normalizedRange = string.IsNullOrWhiteSpace(range) ? DefaultRange : range.Trim().ToLowerInvariant();

            if (!ValidRanges.Contains(normalizedRange))
            {
                return PriceHistoryResult.Fail(
                    PriceHistoryRequestStatus.InvalidRange,
                    $"Invalid range '{range}'. Supported values: 30d, 3m, 6m, 1y.");
            }

            var productExists = await _productRepository.ProductExistsAsync(productId);
            if (!productExists)
            {
                return PriceHistoryResult.Fail(PriceHistoryRequestStatus.ProductNotFound, "Product not found.");
            }

            var storeProduct = await _productRepository.GetStoreProductForPriceHistoryAsync(productId, storeId);
            if (storeProduct == null)
            {
                return PriceHistoryResult.Fail(
                    PriceHistoryRequestStatus.StoreNotAssociatedWithProduct,
                    $"Store {storeId} is not associated with product {productId}.");
            }

            var fromUtc = ResolveRangeStartUtc(normalizedRange);

            var stats = await _productRepository.GetPriceHistoryStatsAsync(storeProduct.StoreProductId, fromUtc);

            var dto = new PriceHistoryResponseDto
            {
                ProductId = productId,
                StoreId = storeId,
                Range = normalizedRange,
                Currency = Currency,
                Current = storeProduct.CurrentPrice,
                Lowest = stats.Lowest,
                Highest = stats.Highest,
                Average = stats.Average != null ? Math.Round(stats.Average.Value, 2) : null,
                Data = stats.Points.Select(ph => new PriceHistoryPointDto
                {
                    Date = ph.RecordedAt!.Value,
                    Price = ph.Price
                }).ToList()
            };

            return PriceHistoryResult.Success(dto);
        }

        private static DateTime ResolveRangeStartUtc(string range)
        {
            var now = DateTime.UtcNow;
            return range switch
            {
                "30d" => now.AddDays(-30),
                "3m" => now.AddMonths(-3),
                "6m" => now.AddMonths(-6),
                "1y" => now.AddYears(-1),
                _ => now.AddMonths(-3)
            };
        }

        public async Task RecordClickAndRedirectAsync(int productId)
        {
            await _productRepository.RecordProductClickAsync(productId);
        }

        public async Task<FilterOptionsResponseDto> GetFilterOptionsAsync()
        {
            var categories = await _productRepository.GetAllCategoriesAsync();
            var stores = await _productRepository.GetAllStoresAsync();
            var brands = await _productRepository.GetAllBrandsAsync();

            return new FilterOptionsResponseDto
            {
                Categories = categories.Select(c => new CategoryFilterDto { CategoryId = c.CategoryId, Name = c.Name }),
                Stores = stores.Select(s => new StoreFilterDto { StoreId = s.StoreId, StoreName = s.StoreName }),
                Brands = brands
            };
        }

        public async Task<IEnumerable<SearchSuggestionDto>> GetAutocompleteSuggestionsAsync(string query, string lang = "en", int limit = 8)
        {
            var trimmedQuery = query?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmedQuery))
                return Enumerable.Empty<SearchSuggestionDto>();

            var tokens = SearchTextHelper.Tokenize(trimmedQuery);
            if (!tokens.Any())
                tokens = new List<string> { trimmedQuery };

            var candidates = (await _productRepository.GetAutocompleteCandidatesAsync(tokens)).ToList();
            if (!candidates.Any())
                return Enumerable.Empty<SearchSuggestionDto>();

            var clickCounts = await _productRepository.GetClickCountsByProductIdsAsync(
                candidates.Select(p => p.ProductId));

            return AutocompleteSuggestionBuilder.Build(trimmedQuery, tokens, candidates, clickCounts, lang, limit);
        }

        // ================================================================
        // Best Deals (PERFORMANCE FIX).
        //
        // Deal definition (unchanged):
        //   currentPrice  = StoreProduct.CurrentPrice (authoritative "now" price - same convention as
        //                   Price History; never derived from PriceHistory).
        //   previousPrice = the immediately preceding valid recorded price for THAT SAME store
        //                   offer - never mixed across stores/offers of the same product.
        //   priceDropAmount     = previousPrice - currentPrice
        //   priceDropPercentage = (priceDropAmount / previousPrice) * 100
        //   Qualifies only when previousPrice > currentPrice > 0.
        //   One best-qualifying offer kept per product; ordered by % desc, amount desc, ProductId asc.
        //
        // CHANGED: all of the above - previous-price resolution, drop qualification, best-offer-per-
        // product selection, and final ordering - now happen INSIDE
        // ProductRepository.GetRankedBestDealsPageAsync, in SQL, together with Skip/Take pagination.
        // This service method no longer does any of that in LINQ-to-Objects; it only takes the
        // already-ranked page and enriches it (favorites, optional historical stats) - and that
        // enrichment only ever runs for the `pageSize` rows actually being returned.
        // ================================================================

        public async Task<PagedResponse<BestDealResponseDto>> GetBestDealsAsync(
            int pageNumber, int pageSize, string lang = "en", string? currentUserId = null)
        {
            if (pageNumber < 1) pageNumber = 1;
            if (pageSize < 1) pageSize = 12;

            var (pageRows, totalCount) = await _productRepository.GetRankedBestDealsPageAsync(pageNumber, pageSize);
            var rankedItems = pageRows.ToList();

            if (!rankedItems.Any())
            {
                return new PagedResponse<BestDealResponseDto>
                {
                    Items = Enumerable.Empty<BestDealResponseDto>(),
                    TotalCount = totalCount,
                    Page = pageNumber,
                    PageSize = pageSize
                };
            }

            // Optional historical metrics - queried ONLY for the store offers on this page, never for
            // the whole catalog. Never used to define what counts as a deal.
            var historicalStats = await _productRepository.GetHistoricalPriceStatsForStoreProductsAsync(
                rankedItems.Select(x => x.StoreProductId));

            // IsFavourite - same batch mechanism as Search/Popular (one query for the page).
            var favoritedProductIds = await _favoriteRepository.GetFavoritedProductIdsAsync(
                currentUserId, rankedItems.Select(x => x.ProductId));

            bool isAr = lang.ToLower() == "ar";

            var items = rankedItems.Select(x =>
            {
                historicalStats.TryGetValue(x.StoreProductId, out var stats);

                return new BestDealResponseDto
                {
                    ProductId = x.ProductId,
                    ProductName = isAr ? x.ProductNameAr : x.ProductNameEn,
                    Brand = x.Brand,
                    ImageUrl = x.ImageUrl,
                    CurrentPrice = x.CurrentPrice,
                    PreviousPrice = x.PreviousPrice,
                    PriceDropAmount = x.PriceDropAmount,
                    PriceDropPercentage = x.PriceDropPercentage,
                    StoreId = x.StoreId,
                    StoreName = x.StoreName,
                    Currency = Currency,
                    StoreLogoUrl = x.StoreLogoUrl,
                    IsFavourite = favoritedProductIds.Contains(x.ProductId),
                    LowestHistoricalPrice = stats.Lowest,
                    HighestHistoricalPrice = stats.Highest,
                    AverageHistoricalPrice = stats.Average.HasValue ? Math.Round(stats.Average.Value, 2) : null
                };
            }).ToList();

            return new PagedResponse<BestDealResponseDto>
            {
                Items = items,
                TotalCount = totalCount,
                Page = pageNumber,
                PageSize = pageSize
            };
        }

        // ================================================================
        // Product Features.
        // ================================================================
        public async Task<ProductFeaturesResponseDto?> GetProductFeaturesAsync(int productId, string lang = "en")
        {
            var product = await _productRepository.GetProductForFeaturesAsync(productId);
            if (product == null)
                return null; // controller maps this to 404, same convention as GetProductDetailsAsync

            var features = ProductFeatureParser.BuildFeatures(product, lang);

            return new ProductFeaturesResponseDto
            {
                ProductId = productId,
                Features = features
            };
        }
    }
}