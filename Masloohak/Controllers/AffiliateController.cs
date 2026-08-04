using Masloohak.Core.DTOs;
using Masloohak.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Masloohak.API.Controllers
{
    [ApiController]
    [Route("api/admin/affiliate")]
    [Authorize(Roles = "Admin")] 
    public class AffiliateController : ControllerBase
    {
        private readonly IAffiliateService _affiliateService;

        public AffiliateController(IAffiliateService affiliateService)
        {
            _affiliateService = affiliateService;
        }

        [HttpGet("stores")]
        public async Task<IActionResult> GetStores()
        {
            var stores = await _affiliateService.GetAllStoresAsync();
            return Ok(stores);
        }

        [HttpGet("{storeId}")]
        public async Task<IActionResult> GetStoreSettings(int storeId)
        {
            var settings = await _affiliateService.GetStoreSettingsAsync(storeId);
            if (settings == null) return NotFound(new { message = "Store not found." });
            return Ok(settings);
        }

        [HttpPut("{storeId}")]
        public async Task<IActionResult> UpdateStoreSettings(int storeId, [FromBody] UpdateAffiliateSettingsDto dto)
        {
            var result = await _affiliateService.UpdateStoreSettingsAsync(storeId, dto);
            if (!result) return NotFound(new { message = "Store not found." });
            return Ok(new { message = "Affiliate settings updated successfully." });
        }

        [HttpPost("{storeId}/generate")]
        public async Task<IActionResult> GenerateAffiliateLinks(int storeId)
        {
            int updatedCount = await _affiliateService.GenerateAffiliateLinksAsync(storeId);
            return Ok(new { message = $"Successfully generated affiliate links for {updatedCount} products." });
        }

        [HttpPost("{storeId}/clear")]
        public async Task<IActionResult> ClearAffiliateLinks(int storeId)
        {
            int clearedCount = await _affiliateService.ClearAffiliateLinksAsync(storeId);
            return Ok(new { message = $"Successfully cleared affiliate links for {clearedCount} products." });
        }
    }
}