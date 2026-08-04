using System.Collections.Generic;
using System.Threading.Tasks;
using Masloohak.Core.DTOs.Common;
using Masloohak.Core.DTOs.Products;

namespace Masloohak.Core.Interfaces
{
    public interface IProductService
    {
        // Optional `currentUserId`, supplied by the controller from the JWT
        // (ClaimTypes.NameIdentifier), so each returned ProductCardResponseDto can carry the
        // correct per-user IsFavourite flag. Null for anonymous callers -> IsFavourite = false.
        Task<PagedResponse<ProductCardResponseDto>> SearchProductsAsync(ProductSearchRequestDto request, string lang = "en", string? currentUserId = null);

        Task<ProductDetailsResponseDto?> GetProductDetailsAsync(int productId, string lang = "en");

        // PopularScore combines clicks + search activity (see ProductService). Optional
        // pageNumber/pageSize for proper paging, kept alongside `count` (top-N, unchanged legacy
        // behavior) for backward compatibility. If pageNumber+pageSize are supplied they take
        // precedence over `count`.
        Task<IEnumerable<ProductCardResponseDto>> GetPopularProductsAsync(
            int? count = null, string lang = "en", string? currentUserId = null,
            int? pageNumber = null, int? pageSize = null);

        Task<PriceHistoryResult> GetPriceHistoryAsync(int productId, int storeId, string range);

        Task RecordClickAndRedirectAsync(int productId);
        Task<FilterOptionsResponseDto> GetFilterOptionsAsync();
        Task<IEnumerable<SearchSuggestionDto>> GetAutocompleteSuggestionsAsync(string query, string lang = "en", int limit = 8);

        // Best Deals (PERFORMANCE FIX): ranking, filtering, best-offer-per-product selection,
        // ordering, and pagination are now all pushed to SQL inside the repository - see
        // ProductRepository.GetRankedBestDealsPageAsync. CHANGED: the legacy top-N `limit` param is
        // removed; pageNumber/pageSize are now required, and the response is a PagedResponse so the
        // frontend gets TotalCount/HasNextPage the same way it already does for Search.
        Task<PagedResponse<BestDealResponseDto>> GetBestDealsAsync(
            int pageNumber, int pageSize, string lang = "en", string? currentUserId = null);

        // Product Features - returns null only when the product itself doesn't exist (same
        // null-means-404 convention as GetProductDetailsAsync); an existing product with nothing
        // extractable returns Features = [].
        Task<ProductFeaturesResponseDto?> GetProductFeaturesAsync(int productId, string lang = "en");
    }
}