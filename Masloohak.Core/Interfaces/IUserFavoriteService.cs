using System.Collections.Generic;
using System.Threading.Tasks;
using Masloohak.Core.DTOs.Users;

namespace Masloohak.Core.Interfaces
{
    public interface IUserFavoriteService
    {
        Task<IEnumerable<FavoriteResponseDto>> GetUserFavoritesAsync(string userId, string lang = "en");
        Task<bool> IsFavoriteAsync(string userId, int productId);
        Task AddFavoriteAsync(string userId, int productId);
        Task RemoveFavoriteAsync(string userId, int productId);
    }
}