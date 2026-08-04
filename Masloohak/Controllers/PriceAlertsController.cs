using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Masloohak.Core.DTOs.Users;
using Masloohak.Core.Interfaces;

namespace Masloohak.API.Controllers
{
    [Route("api/price-alerts")]
    [ApiController]
    [Authorize]
    public class PriceAlertsController : ControllerBase
    {
        private readonly IPriceAlertService _alertService;

        public PriceAlertsController(IPriceAlertService alertService)
        {
            _alertService = alertService;
        }

        [HttpGet]
        public async Task<ActionResult<IEnumerable<PriceAlertResponseDto>>> GetAlerts([FromHeader(Name = "Accept-Language")] string lang = "en")
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var alerts = await _alertService.GetUserAlertsAsync(userId, lang);
            return Ok(alerts);
        }

        [HttpPost]
        public async Task<IActionResult> CreateAlert([FromBody] CreatePriceAlertDto dto)
        {
            if (!ModelState.IsValid)
                return BadRequest(ModelState);

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            await _alertService.CreateAlertAsync(userId, dto);
            return Ok(new { Message = "Price alert created successfully." });
        }

        [HttpDelete("{id:long}")]
        public async Task<IActionResult> DeleteAlert(long id)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            await _alertService.DeleteAlertAsync(id, userId);
            return Ok(new { Message = "Price alert deleted successfully." });
        }
    }
}