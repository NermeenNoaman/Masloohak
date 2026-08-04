using System.Collections.Generic;
using System.Threading.Tasks;
using Masloohak.Core.DTOs.Products;

namespace Masloohak.Core.Interfaces
{
    public interface ISimilarProductService
    {
        // CHANGED: added optional `currentUserId` so each SimilarProductResponseDto can carry the
        // correct per-user IsFavourite flag, same pattern as IProductService. Scoring formula/logic
        // is untouched.
        Task<IEnumerable<SimilarProductResponseDto>> GetSimilarProductsAsync(int productId, string lang = "en", int limit = 10, string? currentUserId = null);
    }
}