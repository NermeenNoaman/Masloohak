using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Masloohak.Core.DTOs.Users;
using Masloohak.Core.Interfaces;

namespace Masloohak.API.Controllers
{
    [Route("api/favorites")]
    [ApiController]
    [Authorize]
    public class FavoritesController : ControllerBase
    {
        private readonly IUserFavoriteService _favoriteService;

        public FavoritesController(IUserFavoriteService favoriteService)
        {
            _favoriteService = favoriteService;
        }

        [HttpGet]
        public async Task<ActionResult<IEnumerable<FavoriteResponseDto>>> GetFavorites([FromHeader(Name = "Accept-Language")] string lang = "en")
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var favorites = await _favoriteService.GetUserFavoritesAsync(userId, lang);
            return Ok(favorites);
        }

        [HttpPost("{productId:int}")]
        public async Task<IActionResult> AddFavorite(int productId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            await _favoriteService.AddFavoriteAsync(userId, productId);
            return Ok(new { Message = "Product added to favorites successfully." });
        }

        [HttpDelete("{productId:int}")]
        public async Task<IActionResult> RemoveFavorite(int productId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            await _favoriteService.RemoveFavoriteAsync(userId, productId);
            return Ok(new { Message = "Product removed from favorites successfully." });
        }

        [HttpGet("check/{productId:int}")]
        public async Task<ActionResult> CheckFavorite(int productId)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var isFavorite = await _favoriteService.IsFavoriteAsync(userId, productId);
            return Ok(new { isFavorite });
        }
    }
}