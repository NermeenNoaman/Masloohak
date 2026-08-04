using Masloohak.Infrastructure.Scraping.Extra;

namespace Masloohak.Infrastructure.Jobs
{
    public class ExtraUpdatePriceJob
    {
        private readonly ExtraUpdatePriceService _service;

        public ExtraUpdatePriceJob(ExtraUpdatePriceService service)
        {
            _service = service;
        }

        public async Task RunAsync()
        {
            await _service.UpdateProductPriceAsync();
        }
    }
}