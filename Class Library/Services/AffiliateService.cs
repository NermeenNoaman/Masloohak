using Masloohak.Core.DTOs;
using Masloohak.Core.Interfaces;

namespace Masloohak.Infrastructure.Services
{
    public class AffiliateService : IAffiliateService
    {
        private readonly IAffiliateRepository _affiliateRepository;

        public AffiliateService(IAffiliateRepository affiliateRepository)
        {
            _affiliateRepository = affiliateRepository;
        }

        public async Task<IEnumerable<AffiliateSettingsDto>> GetAllStoresAsync()
        {
            var stores = await _affiliateRepository.GetAllStoresAsync();
            return stores.Select(s => new AffiliateSettingsDto
            {
                StoreId = s.StoreId,
                StoreName = s.StoreName,
                AffiliateTemplate = s.AffiliateTemplate,
                AffiliateTag = s.AffiliateTag
            });
        }

        public async Task<AffiliateSettingsDto?> GetStoreSettingsAsync(int storeId)
        {
            var store = await _affiliateRepository.GetStoreByIdAsync(storeId);
            if (store == null) return null;

            return new AffiliateSettingsDto
            {
                StoreId = store.StoreId,
                StoreName = store.StoreName,
                AffiliateTemplate = store.AffiliateTemplate,
                AffiliateTag = store.AffiliateTag
            };
        }

        public async Task<bool> UpdateStoreSettingsAsync(int storeId, UpdateAffiliateSettingsDto dto)
        {
            var store = await _affiliateRepository.GetStoreByIdAsync(storeId);
            if (store == null) return false;

            await _affiliateRepository.UpdateStoreAffiliateSettingsAsync(storeId, dto.AffiliateTemplate, dto.AffiliateTag);
            return true;
        }

        public async Task<int> GenerateAffiliateLinksAsync(int storeId)
        {
            var store = await _affiliateRepository.GetStoreByIdAsync(storeId);
            if (store == null || string.IsNullOrWhiteSpace(store.AffiliateTemplate))
                return 0;

            var products = await _affiliateRepository.GetStoreProductsByStoreIdAsync(storeId);
            int count = 0;

            foreach (var product in products)
            {
                if (!string.IsNullOrEmpty(product.OriginalUrl))
                {
                    string generatedUrl = store.AffiliateTemplate
                        .Replace("{originalUrl}", Uri.EscapeDataString(product.OriginalUrl))
                        .Replace("{tag}", store.AffiliateTag ?? string.Empty);

                    if (!store.AffiliateTemplate.Contains("{originalUrl}"))
                    {
                        generatedUrl = $"{product.OriginalUrl}{(product.OriginalUrl.Contains("?") ? "&" : "?")}tag={store.AffiliateTag}";
                    }

                    product.AffiliateUrl = generatedUrl;
                    count++;
                }
            }

            await _affiliateRepository.UpdateStoreProductsAsync(products);
            return count;
        }

        public async Task<int> ClearAffiliateLinksAsync(int storeId)
        {
            var products = await _affiliateRepository.GetStoreProductsByStoreIdAsync(storeId);
            int count = 0;

            foreach (var product in products)
            {
                if (!string.IsNullOrEmpty(product.AffiliateUrl))
                {
                    product.AffiliateUrl = null;
                    count++;
                }
            }

            await _affiliateRepository.UpdateStoreProductsAsync(products);
            return count;
        }
    }
}