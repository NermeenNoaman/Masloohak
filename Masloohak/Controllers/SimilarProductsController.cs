using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Masloohak.Core.DTOs.Products;
using Masloohak.Core.Interfaces;

namespace Masloohak.API.Controllers
{
    [Route("api/products")]
    [ApiController]
    public class SimilarProductsController : ControllerBase
    {
        private readonly ISimilarProductService _similarProductService;

        public SimilarProductsController(ISimilarProductService similarProductService)
        {
            _similarProductService = similarProductService;
        }

        [HttpGet("{productId:int}/similar")]
        public async Task<ActionResult<IEnumerable<SimilarProductResponseDto>>> GetSimilarProducts(
            int productId,
            [FromHeader(Name = "Accept-Language")] string lang = "en",
            [FromQuery] int limit = 10)
        {
            // NEW: optional auth, same pattern as ProductsController.
            var currentUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var similarProducts = await _similarProductService.GetSimilarProductsAsync(productId, lang, limit, currentUserId);
            return Ok(similarProducts);
        }
    }
}