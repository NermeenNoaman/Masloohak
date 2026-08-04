using Masloohak.Infrastructure.Scraping.Amazon;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;
using Hangfire;
using System.Globalization;

namespace Masloohak.Jobs
{
    /// <summary>
    /// Standalone job. Only ever calls AmazonProductDetailsService.UpdateProductDetailsAsync().
    /// Does not reference, call, or modify anything belonging to Discovery or UpdatePrice.
    ///
    /// [DisableConcurrentExecution] ensures Hangfire never runs a second instance of this job
    /// while a previous run is still in progress, which — combined with the shared ZenRows
    /// concurrency limiter in ZenRowsHelper — prevents the kind of overlapping/parallel job
    /// execution that was overwhelming ZenRows and causing "response ended prematurely" errors.
    /// </summary>
    public class AmazonUpdateDetailsJob
    {
        private readonly AmazonProductDetailsService _service;
        private readonly ILogger<AmazonUpdateDetailsJob> _logger;

        public AmazonUpdateDetailsJob(AmazonProductDetailsService service, ILogger<AmazonUpdateDetailsJob> logger)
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

                if (!forceRun && week % 2 != 0)
                    return;

                await _service.UpdateProductDetailsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AmazonUpdateDetailsJob failed unexpectedly.");
            }
        }
    }
}