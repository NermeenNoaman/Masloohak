using System.Collections.Generic;
using System.Threading.Tasks;
using Masloohak.Core.DTOs.Products;
using Masloohak.Core.Entities;

namespace Masloohak.Core.Interfaces
{
    public interface IProductRepository
    {
        Task<(IEnumerable<Product> Items, int TotalCount)> SearchAsync(
            string? query,
            int? categoryId,
            List<string>? brands,
            List<int>? storeIds,
            decimal? minPrice,
            decimal? maxPrice,
            int sortBy,
            int pageNumber,
            int pageSize);

        Task<Product?> GetProductDetailsAsync(int productId);

        Task<bool> ProductExistsAsync(int productId);

        Task<StoreProduct?> GetStoreProductForPriceHistoryAsync(int productId, int storeId);

        Task<PriceHistoryStatsResult> GetPriceHistoryStatsAsync(int storeProductId, System.DateTime fromUtc);

        Task<Dictionary<int, decimal>> GetAveragePricesByProductIdsAsync(IEnumerable<int> productIds);

        Task RecordProductClickAsync(int productId);

        Task LogSearchAsync(string query, int resultCount);

        Task<IEnumerable<string>> GetAllBrandsAsync();

        Task<IEnumerable<Category>> GetAllCategoriesAsync();

        Task<IEnumerable<Store>> GetAllStoresAsync();

        Task<IEnumerable<Product>> GetAutocompleteCandidatesAsync(IEnumerable<string> tokens, int candidateCap = 100);

        Task<Dictionary<int, int>> GetClickCountsByProductIdsAsync(IEnumerable<int> productIds);

        // ================================================================
        // Best Deals support (PERFORMANCE FIX).
        //
        // CHANGED: the old GetActiveStoreProductCandidatesForDealsAsync() +
        // GetRecentPriceHistoryForStoreProductsAsync() pair loaded every qualifying StoreProduct in
        // the catalog (plus its recent PriceHistory rows) into .NET, and only then computed
        // previous-price/drop%, grouped to one-offer-per-product, sorted, and paged - all in
        // LINQ-to-Objects. That is why pageSize=12 didn't actually limit the DB work.
        //
        // NEW: a single method that pushes previous-price resolution, drop qualification, the
        // one-best-offer-per-product selection, the final ordering (DropPercentage desc,
        // DropAmount desc, ProductId asc), and Skip/Take pagination all into the SQL query. SQL
        // Server returns only the requested page - see ProductRepository for the implementation and
        // an important note on verifying the generated SQL.
        // ================================================================
        Task<(IEnumerable<BestDealRankedCandidateDto> Items, int TotalCount)> GetRankedBestDealsPageAsync(
            int pageNumber, int pageSize);

        /// Optional Min/Max/Avg over each store product's full PriceHistory. Intended to be called
        /// ONLY on an already-limited/paged result set so it stays a single cheap batch query rather
        /// than scanning history for every candidate in the catalog.
        Task<Dictionary<int, (decimal? Lowest, decimal? Highest, decimal? Average)>> GetHistoricalPriceStatsForStoreProductsAsync(
            IEnumerable<int> storeProductIds);

        // ================================================================
        // Product Features support. Loads ONLY the scalar Product columns the feature parser
        // needs (Brand, ModelNumber, ProductNameEn/Ar, Specs) - no StoreProducts/Category/PriceHistory
        // - per the Features API performance requirement.
        // ================================================================
        Task<Product?> GetProductForFeaturesAsync(int productId);

        // ================================================================
        // Popular Products support.
        // ================================================================

        /// One row per product (its cheapest active offer + click count + store count), produced by
        /// a single grouped SQL query. Replaces the old approach of loading every Product with its
        /// full StoreProducts/Store/Category graph just to rank by click count (PERFORMANCE).
        Task<IEnumerable<PopularProductCandidateDto>> GetActiveProductCandidatesForPopularAsync();

        /// Search-activity signal for Popular ranking: for each distinct Product.Brand, how many
        /// SearchLog.SearchQuery rows (within the last 90 days) mention that brand (case-insensitive
        /// substring match). This is intentionally NOT cheap to compute from scratch (SearchLogs
        /// stores free text, not a ProductId) - callers MUST cache the result (see ProductService)
        /// rather than calling this on every request.
        Task<Dictionary<string, int>> GetSearchCountsByBrandAsync();
    }
}