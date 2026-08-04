using Hangfire;
using Masloohak.Infrastructure.Scraping.Amazon;

namespace Masloohak.Infrastructure.Jobs
{
    public class AmazonUpdatePriceJob
    {
        private readonly AmazonPriceService _service;

        public AmazonUpdatePriceJob(AmazonPriceService service)
        {
            _service = service;
        }

        [DisableConcurrentExecution(timeoutInSeconds: 60 * 60 * 6)]
        public async Task RunAsync()
        {
            await _service.UpdateProductPriceAsync();
        }
    }
}