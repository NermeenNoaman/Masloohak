using Masloohak.Core.Entities;
using Masloohak.Core.DTOs;

namespace Masloohak.Core.Interfaces
{
    public interface IAffiliateRepository
    {
        Task<IEnumerable<Store>> GetAllStoresAsync();
        Task<Store?> GetStoreByIdAsync(int storeId);
        Task UpdateStoreAffiliateSettingsAsync(int storeId, string? template, string? tag);
        Task<IEnumerable<StoreProduct>> GetStoreProductsByStoreIdAsync(int storeId);
        Task UpdateStoreProductsAsync(IEnumerable<StoreProduct> storeProducts);
    }
}