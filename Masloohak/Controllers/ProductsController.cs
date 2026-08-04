using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Masloohak.Core.DTOs.Common;
using Masloohak.Core.DTOs.Products;
using Masloohak.Core.Interfaces;

namespace Masloohak.API.Controllers
{
    [Route("api/products")]
    [ApiController]
    public class ProductsController : ControllerBase
    {
        private readonly IProductService _productService;

        public ProductsController(IProductService productService)
        {
            _productService = productService;
        }

        [HttpGet("search")]
        public async Task<ActionResult<PagedResponse<ProductCardResponseDto>>> Search([FromQuery] ProductSearchRequestDto request, [FromHeader(Name = "Accept-Language")] string lang = "en")
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var result = await _productService.SearchProductsAsync(request, lang, currentUserId);
            return Ok(result);
        }

        [HttpGet("{id:int}")]
        public async Task<ActionResult<ProductDetailsResponseDto>> GetById(int id, [FromHeader(Name = "Accept-Language")] string lang = "en")
        {
            var product = await _productService.GetProductDetailsAsync(id, lang);
            if (product == null)
                return NotFound(new { Message = "Product not found." });

            return Ok(product);
        }

        // Popular - powers the Home page "Popular" section.
        // pageNumber/pageSize for clean pagination (takes precedence over `count` when both are
        // supplied). `count` (top-N) still works unchanged for existing callers.
        [HttpGet("popular")]
        public async Task<ActionResult<IEnumerable<ProductCardResponseDto>>> GetPopular(
            [FromQuery] int? count = null,
            [FromQuery] int? pageNumber = null,
            [FromQuery] int? pageSize = null,
            [FromHeader(Name = "Accept-Language")] string lang = "en")
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var popular = await _productService.GetPopularProductsAsync(count, lang, currentUserId, pageNumber, pageSize);
            return Ok(popular);
        }

        [HttpGet("{id:int}/price-history")]
        public async Task<ActionResult<PriceHistoryResponseDto>> GetPriceHistory(
            int id,
            [FromQuery] int? storeId,
            [FromQuery] string range = "3m")
        {
            if (!storeId.HasValue)
            {
                return BadRequest(new { Message = "storeId is required for Price History. Provide the storeId of the specific store offer you want history for." });
            }

            var result = await _productService.GetPriceHistoryAsync(id, storeId.Value, range);

            return result.Status switch
            {
                PriceHistoryRequestStatus.Success => Ok(result.Data),
                PriceHistoryRequestStatus.ProductNotFound => NotFound(new { Message = result.ErrorMessage }),
                PriceHistoryRequestStatus.StoreNotAssociatedWithProduct => NotFound(new { Message = result.ErrorMessage }),
                PriceHistoryRequestStatus.InvalidRange => BadRequest(new { Message = result.ErrorMessage }),
                _ => StatusCode(500)
            };
        }

        [HttpPost("{id:int}/click")]
        public async Task<IActionResult> RecordClick(int id)
        {
            await _productService.RecordClickAndRedirectAsync(id);
            return Ok(new { Message = "Click recorded successfully." });
        }

        [HttpGet("filters")]
        public async Task<ActionResult<FilterOptionsResponseDto>> GetFilters()
        {
            var filters = await _productService.GetFilterOptionsAsync();
            return Ok(filters);
        }

        [HttpGet("autocomplete")]
        public async Task<ActionResult<IEnumerable<SearchSuggestionDto>>> Autocomplete(
            [FromQuery] string query,
            [FromHeader(Name = "Accept-Language")] string lang = "en",
            [FromQuery] int limit = 8)
        {
            var suggestions = await _productService.GetAutocompleteSuggestionsAsync(query, lang, limit);
            return Ok(suggestions);
        }

        // Best Deals - powers the Home page "Best Deals" section.
        // CHANGED (performance fix): the legacy `limit` (top-N) query param is removed. Pagination is
        // now required and pushed all the way to SQL Server (see ProductRepository /
        // ProductService.GetBestDealsAsync), and the response is a PagedResponse<BestDealResponseDto>
        // with TotalCount/HasNextPage, matching the Search endpoint's conventions.
        [HttpGet("best-deals")]
        public async Task<ActionResult<PagedResponse<BestDealResponseDto>>> GetBestDeals(
            [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = 12,
            [FromHeader(Name = "Accept-Language")] string lang = "en")
        {
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var deals = await _productService.GetBestDealsAsync(pageNumber, pageSize, lang, currentUserId);
            return Ok(deals);
        }

        // Product Features - dedicated endpoint for the Product Details "Features" section.
        [HttpGet("{productId:int}/features")]
        public async Task<ActionResult<ProductFeaturesResponseDto>> GetFeatures(
            int productId,
            [FromHeader(Name = "Accept-Language")] string lang = "en")
        {
            var result = await _productService.GetProductFeaturesAsync(productId, lang);
            if (result == null)
                return NotFound(new { Message = "Product not found." });

            return Ok(result);
        }
    }
}