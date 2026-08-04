using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Masloohak.Infrastructure.Repositories
{
    public class AffiliateRepository : IAffiliateRepository
    {
        private readonly MasloohakDbContext _context;

        public AffiliateRepository(MasloohakDbContext context)
        {
            _context = context;
        }

        public async Task<IEnumerable<Store>> GetAllStoresAsync()
        {
            return await _context.Stores.ToListAsync();
        }

        public async Task<Store?> GetStoreByIdAsync(int storeId)
        {
            return await _context.Stores.FindAsync(storeId);
        }

        public async Task UpdateStoreAffiliateSettingsAsync(int storeId, string? template, string? tag)
        {
            var store = await _context.Stores.FindAsync(storeId);
            if (store != null)
            {
                store.AffiliateTemplate = template;
                store.AffiliateTag = tag;
                await _context.SaveChangesAsync();
            }
        }

        public async Task<IEnumerable<StoreProduct>> GetStoreProductsByStoreIdAsync(int storeId)
        {
            return await _context.StoreProducts
                .Where(sp => sp.StoreId == storeId)
                .ToListAsync();
        }

        public async Task UpdateStoreProductsAsync(IEnumerable<StoreProduct> storeProducts)
        {
            _context.StoreProducts.UpdateRange(storeProducts);
            await _context.SaveChangesAsync();
        }
    }
}