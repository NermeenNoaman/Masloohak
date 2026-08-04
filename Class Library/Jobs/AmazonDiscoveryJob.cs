using Class_Library.Scraping.Amazon;
using System.Globalization;

namespace Masloohak.Infrastructure.Jobs
{
    public class AmazonDiscoveryJob
    {
        private readonly AmazonDiscoveryService _service;

        public AmazonDiscoveryJob(AmazonDiscoveryService service)
        {
            _service = service;
        }

        public async Task RunAsync()
        {
            bool forceRun = true;

            int week = ISOWeek.GetWeekOfYear(DateTime.UtcNow);

            if (!forceRun && week % 2 != 0)
                return;

            await _service.DiscoverProductsAsync();
        }
    }
}