using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;

namespace Masloohak.Infrastructure.Jobs
{
    public class PriceAlertCheckJob
    {
        private readonly IPriceAlertRepository _alertRepository;
        private readonly IEmailService _emailService;
        private readonly IEmailTemplateBuilder _templateBuilder;
        private readonly UserManager<ApplicationUser> _userManager;
        private readonly ILogger<PriceAlertCheckJob> _logger;

        public PriceAlertCheckJob(
            IPriceAlertRepository alertRepository,
            IEmailService emailService,
            IEmailTemplateBuilder templateBuilder,
            UserManager<ApplicationUser> userManager,
            ILogger<PriceAlertCheckJob> logger)
        {
            _alertRepository = alertRepository;
            _emailService = emailService;
            _templateBuilder = templateBuilder;
            _userManager = userManager;
            _logger = logger;
        }

        public async Task RunAsync()
        {
            _logger.LogInformation("Starting PriceAlertCheckJob execution at {time}", DateTime.UtcNow);

            var activeAlerts = await _alertRepository.GetActiveUntriggeredAlertsAsync();

            foreach (var alert in activeAlerts)
            {
                try
                {
                    if (alert.Product == null || alert.Product.StoreProducts == null)
                        continue;

                    // Get current lowest price dynamically
                    var activeStoreProducts = alert.Product.StoreProducts.Where(sp => sp.IsActive && sp.CurrentPrice > 0).ToList();
                    if (!activeStoreProducts.Any())
                        continue;

                    decimal currentLowestPrice = activeStoreProducts.Min(sp => sp.CurrentPrice);

                    // Check if current price meets or beats target price
                    if (currentLowestPrice <= alert.TargetPrice)
                    {
                        var user = await _userManager.FindByIdAsync(alert.UserId);
                        if (user == null || string.IsNullOrEmpty(user.Email))
                            continue;

                        string productName = alert.Product.ProductNameEn;
                        string productUrl = $"https://masloohak.com/product/{alert.ProductId}"; // Adjust domain as needed

                        string htmlBody = _templateBuilder.BuildPriceAlertEmail(
                            productName,
                            currentLowestPrice,
                            alert.TargetPrice,
                            productUrl
                        );

                        // Send real email notification
                        await _emailService.SendEmailAsync(
                            user.Email,
                            "Price Alert - Masloohak",
                            htmlBody
                        );

                        // Mark alert as triggered so it doesn't spam emails
                        await _alertRepository.MarkAlertAsTriggeredAsync(alert.AlertId);

                        _logger.LogInformation("Price alert triggered and email sent for AlertId {alertId} to User {email}", alert.AlertId, user.Email);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing price alert ID {alertId}", alert.AlertId);
                }
            }

            _logger.LogInformation("Completed PriceAlertCheckJob execution.");
        }
    }
}