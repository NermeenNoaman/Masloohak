using Masloohak.Infrastructure.Scraping.Saco;

namespace Masloohak.Infrastructure.Jobs
{
    public class SacoUpdatePriceJob
    {
        private readonly SacoUpdatePriceService _service;

        public SacoUpdatePriceJob(SacoUpdatePriceService service)
        {
            _service = service;
        }

        public async Task RunAsync()
        {
            await _service.UpdateProductPricesAsync();
        }
    }
}