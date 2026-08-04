using Class_Library.Scraping.Noon;
using Hangfire;
using Masloohak.Infrastructure.Scraping.Noon;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.Threading.Tasks;

namespace Masloohak.Jobs
{
    /// <summary>
    /// Standalone job.
    /// Only calls NoonUpdateDetailsService.UpdateProductDetailsAsync().
    ///
    /// Mirrors AmazonUpdateDetailsJob.
    /// </summary>
    public class NoonUpdateDetailsJob
    {
        private readonly NoonUpdateDetailsService _service;
        private readonly ILogger<NoonUpdateDetailsJob> _logger;

        public NoonUpdateDetailsJob(
            NoonUpdateDetailsService service,
            ILogger<NoonUpdateDetailsJob> logger)
        {
            _service = service;
            _logger = logger;
        }

        [DisableConcurrentExecution(timeoutInSeconds: 60 * 60 * 6)]
        public async Task RunAsync()
        {
            try
            {
                bool forceRun = true;

                int week = ISOWeek.GetWeekOfYear(DateTime.UtcNow);

                if (!forceRun && week % 2 != 1)
                    return;

                await _service.UpdateProductDetailsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NoonUpdateDetailsJob failed unexpectedly.");
            }
        }
    }
}