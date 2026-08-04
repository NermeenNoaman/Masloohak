using System.Threading.Tasks;

namespace Masloohak.Core.Interfaces
{
    public interface IScraperService
    {
        Task DiscoverProductsAsync();
        Task UpdateProductDetailsAsync(int storeProductId, string url);
        Task UpdateProductPriceAsync(int storeProductId, string url);
    }
}