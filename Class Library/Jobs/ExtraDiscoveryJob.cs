using Masloohak.Infrastructure.Scraping.Extra;

namespace Masloohak.Infrastructure.Jobs
{
    public class ExtraDiscoveryJob
    {
        private readonly ExtraDiscoveryService _service;

        public ExtraDiscoveryJob(ExtraDiscoveryService service)
        {
            _service = service;
        }

        public async Task RunAsync()
        {
            await _service.DiscoverProductsAsync();
        }
    }
}