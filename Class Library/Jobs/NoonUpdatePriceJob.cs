using Hangfire;
using Masloohak.Infrastructure.Scraping.Noon;

namespace Masloohak.Infrastructure.Jobs
{
    public class NoonUpdatePriceJob
    {
        private readonly NoonUpdatePriceService _service;

        public NoonUpdatePriceJob(NoonUpdatePriceService service)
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