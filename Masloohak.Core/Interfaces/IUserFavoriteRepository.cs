using System.Collections.Generic;
using System.Threading.Tasks;
using Masloohak.Core.Entities;

namespace Masloohak.Core.Interfaces
{
    public interface IUserFavoriteRepository
    {
        Task<IEnumerable<UserFavorite>> GetUserFavoritesAsync(string userId);
        Task<bool> IsFavoriteAsync(string userId, int productId);
        Task AddFavoriteAsync(UserFavorite favorite);
        Task RemoveFavoriteAsync(string userId, int productId);

        // NEW: batch lookup used by product-listing endpoints (Search, Popular, Similar, etc.) to
        // compute each product's IsFavourite flag in a single query instead of one
        // /api/favorites/check/{productId} round trip per product (N+1 avoidance).
        // Returns an empty set for anonymous users (null/empty userId) or an empty productIds list,
        // rather than throwing - callers can treat every product as IsFavourite=false in that case.
        Task<HashSet<int>> GetFavoritedProductIdsAsync(string? userId, IEnumerable<int> productIds);
    }
}