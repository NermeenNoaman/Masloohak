using Masloohak.Infrastructure.Scraping.Saco;

namespace Masloohak.Infrastructure.Jobs
{
    public class SacoDiscoveryJob
    {
        private readonly SacoDiscoveryService _service;

        public SacoDiscoveryJob(SacoDiscoveryService service)
        {
            _service = service;
        }

        public async Task RunAsync()
        {
            await _service.DiscoverProductsAsync();
        }
    }
}