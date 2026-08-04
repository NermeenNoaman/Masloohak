using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;

namespace Masloohak.Infrastructure.Repositories
{
    public class UserFavoriteRepository : IUserFavoriteRepository
    {
        private readonly MasloohakDbContext _context;

        public UserFavoriteRepository(MasloohakDbContext context)
        {
            _context = context;
        }

        public async Task<IEnumerable<UserFavorite>> GetUserFavoritesAsync(string userId)
        {
            return await _context.UserFavorites
                .Include(f => f.Product)
                    .ThenInclude(p => p.StoreProducts)
                        .ThenInclude(sp => sp.Store)
                .Where(f => f.UserId == userId)
                .OrderByDescending(f => f.BookmarkedAt)
                .ToListAsync();
        }

        public async Task<bool> IsFavoriteAsync(string userId, int productId)
        {
            return await _context.UserFavorites
                .AnyAsync(f => f.UserId == userId && f.ProductId == productId);
        }

        public async Task AddFavoriteAsync(UserFavorite favorite)
        {
            await _context.UserFavorites.AddAsync(favorite);
            await _context.SaveChangesAsync();
        }

        public async Task RemoveFavoriteAsync(string userId, int productId)
        {
            var favorite = await _context.UserFavorites
                .FirstOrDefaultAsync(f => f.UserId == userId && f.ProductId == productId);

            if (favorite != null)
            {
                _context.UserFavorites.Remove(favorite);
                await _context.SaveChangesAsync();
            }
        }

        // NEW: single-query batch lookup. Used by ProductService (Search/Popular) and
        // SimilarProductService to compute IsFavourite for a whole page/list of products at once,
        // instead of calling IsFavoriteAsync (or the /check endpoint) once per product.
        public async Task<HashSet<int>> GetFavoritedProductIdsAsync(string? userId, IEnumerable<int> productIds)
        {
            var ids = productIds?.Distinct().ToList() ?? new List<int>();

            // Anonymous users, or nothing to check against -> nothing can be favorited.
            // This mirrors the existing Favorites system's requirement of an authenticated userId,
            // without making the product listing APIs fail for anonymous callers.
            if (string.IsNullOrEmpty(userId) || !ids.Any())
                return new HashSet<int>();

            var favoritedIds = await _context.UserFavorites
                .AsNoTracking()
                .Where(f => f.UserId == userId && ids.Contains(f.ProductId))
                .Select(f => f.ProductId)
                .ToListAsync();

            return new HashSet<int>(favoritedIds);
        }
    }
}