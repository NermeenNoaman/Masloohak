using Hangfire;
using Masloohak.Infrastructure.Scraping.Amazon;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace Masloohak.Jobs
{
    /// <summary>
    /// ONE-TIME / MANUAL MIGRATION JOB. Only calls
    /// AmazonProductFeatureBackfillService.RunAsync(). Does not touch Discovery, UpdateDetails,
    /// or UpdatePrice. Not scheduled to run automatically (see Program.cs: Cron.Never()) - must
    /// be triggered manually from the Hangfire dashboard for each batch of 5.
    /// </summary>
    public class AmazonUpdateProductFeaturesJob
    {
        private readonly AmazonProductFeatureBackfillService _service;
        private readonly ILogger<AmazonUpdateProductFeaturesJob> _logger;

        public AmazonUpdateProductFeaturesJob(
            AmazonProductFeatureBackfillService service,
            ILogger<AmazonUpdateProductFeaturesJob> logger)
        {
            _service = service;
            _logger = logger;
        }

        [DisableConcurrentExecution(timeoutInSeconds: 60 * 30)]
        public async Task RunAsync()
        {
            try
            {
                await _service.RunAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AmazonUpdateProductFeaturesJob failed unexpectedly.");
            }
        }
    }
}