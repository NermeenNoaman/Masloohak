using Class_Library.Scraping.Noon;
using System.Globalization;

namespace Masloohak.Infrastructure.Jobs
{
    public class NoonDiscoveryJob
    {
        private readonly NoonDiscoveryService _service;

        public NoonDiscoveryJob(NoonDiscoveryService service)
        {
            _service = service;
        }

        public async Task RunAsync()
        {
            bool forceRun = true;

            int week = ISOWeek.GetWeekOfYear(DateTime.UtcNow);

            if (!forceRun && week % 2 == 1)
                return;

            await _service.DiscoverProductsAsync();
        }
    }
}