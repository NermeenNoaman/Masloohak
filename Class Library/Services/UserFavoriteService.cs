using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Masloohak.Core.DTOs.Users;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;

namespace Masloohak.Infrastructure.Services
{
    public class UserFavoriteService : IUserFavoriteService
    {
        private readonly IUserFavoriteRepository _favoriteRepository;

        public UserFavoriteService(IUserFavoriteRepository favoriteRepository)
        {
            _favoriteRepository = favoriteRepository;
        }

        public async Task<IEnumerable<FavoriteResponseDto>> GetUserFavoritesAsync(string userId, string lang = "en")
        {
            var favorites = await _favoriteRepository.GetUserFavoritesAsync(userId);

            return favorites.Select(f =>
            {
                var p = f.Product;
                var activeStoreProducts = p.StoreProducts.Where(sp => sp.IsActive && sp.CurrentPrice > 0).ToList();
                var lowestStoreProduct = activeStoreProducts.OrderBy(sp => sp.CurrentPrice).FirstOrDefault();

                decimal lowestPrice = lowestStoreProduct?.CurrentPrice ?? 0;

                string recommendationStatus = "Good Deal";
                if (activeStoreProducts.Count > 1)
                {
                    var avgPrice = activeStoreProducts.Average(sp => sp.CurrentPrice);
                    if (lowestPrice <= avgPrice * 0.9m) recommendationStatus = "Best Price";
                    else if (lowestPrice >= avgPrice * 1.15m) recommendationStatus = "Price High";
                }
                else if (activeStoreProducts.Count == 1)
                {
                    recommendationStatus = "Best Price";
                }

                return new FavoriteResponseDto
                {
                    FavoriteId = f.FavoriteId,
                    ProductId = p.ProductId,
                    ProductName = lang.ToLower() == "ar" ? p.ProductNameAr : p.ProductNameEn,
                    Brand = p.Brand,
                    ImageUrl = lowestStoreProduct?.ImageUrl,
                    LowestPrice = lowestPrice,
                    RecommendationStatus = recommendationStatus,
                    BookmarkedAt = f.BookmarkedAt
                };
            }).ToList();
        }

        public async Task<bool> IsFavoriteAsync(string userId, int productId)
        {
            return await _favoriteRepository.IsFavoriteAsync(userId, productId);
        }

        public async Task AddFavoriteAsync(string userId, int productId)
        {
            if (!await _favoriteRepository.IsFavoriteAsync(userId, productId))
            {
                var favorite = new UserFavorite
                {
                    UserId = userId,
                    ProductId = productId
                };
                await _favoriteRepository.AddFavoriteAsync(favorite);
            }
        }

        public async Task RemoveFavoriteAsync(string userId, int productId)
        {
            await _favoriteRepository.RemoveFavoriteAsync(userId, productId);
        }
    }
}