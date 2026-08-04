using Masloohak.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Masloohak.API.Controllers
{
    [Route("api/admin")]
    [ApiController]
    [Authorize(Roles = "Admin")] 
    public class AdminController : ControllerBase
    {
        private readonly IUserService _userService;

        public AdminController(IUserService userService)
        {
            _userService = userService;
        }

        [HttpGet("dashboard-stats")]
        public IActionResult GetDashboardStats()
        {
            var stats = new
            {
                TotalProducts = 1250,
                TotalStores = 4,
                ActivePriceAlerts = 340,
                SystemStatus = "Healthy"
            };

            return Ok(stats);
        }

        [HttpGet("users")]
        public async Task<IActionResult> GetUsers([FromQuery] string? search)
        {
            var users = await _userService.GetUsersAsync(search);
            return Ok(users);
        }

        [HttpPut("users/{id}/deactivate")]
        public async Task<IActionResult> DeactivateUser(string id)
        {
            var success = await _userService.SetUserActiveStatusAsync(id, false);
            if (!success)
                return NotFound(new { message = "User not found." });

            return Ok(new { message = "User deactivated successfully." });
        }

        [HttpPut("users/{id}/activate")]
        public async Task<IActionResult> ActivateUser(string id)
        {
            var success = await _userService.SetUserActiveStatusAsync(id, true);
            if (!success)
                return NotFound(new { message = "User not found." });

            return Ok(new { message = "User activated successfully." });
        }
    }
}