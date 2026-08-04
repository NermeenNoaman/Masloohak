using Masloohak.Core.DTOs;

namespace Masloohak.Core.Interfaces
{
    public interface IAffiliateService
    {
        Task<IEnumerable<AffiliateSettingsDto>> GetAllStoresAsync();
        Task<AffiliateSettingsDto?> GetStoreSettingsAsync(int storeId);
        Task<bool> UpdateStoreSettingsAsync(int storeId, UpdateAffiliateSettingsDto dto);
        Task<int> GenerateAffiliateLinksAsync(int storeId);
        Task<int> ClearAffiliateLinksAsync(int storeId);
    }
}