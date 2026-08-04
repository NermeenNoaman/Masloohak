using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Masloohak.Core.DTOs.Users;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;

namespace Masloohak.Infrastructure.Services
{
    public class PriceAlertService : IPriceAlertService
    {
        private readonly IPriceAlertRepository _alertRepository;

        public PriceAlertService(IPriceAlertRepository alertRepository)
        {
            _alertRepository = alertRepository;
        }

        public async Task<IEnumerable<PriceAlertResponseDto>> GetUserAlertsAsync(string userId, string lang = "en")
        {
            var alerts = await _alertRepository.GetUserAlertsAsync(userId);

            return alerts.Select(pa =>
            {
                var p = pa.Product;
                var lowestStoreProduct = p?.StoreProducts?.Where(sp => sp.IsActive && sp.CurrentPrice > 0)
                                                          .OrderBy(sp => sp.CurrentPrice)
                                                          .FirstOrDefault();

                return new PriceAlertResponseDto
                {
                    AlertId = pa.AlertId,
                    ProductId = pa.ProductId,
                    ProductName = p != null ? (lang.ToLower() == "ar" ? p.ProductNameAr : p.ProductNameEn) : string.Empty,
                    ProductImageUrl = lowestStoreProduct?.ImageUrl,
                    TargetPrice = pa.TargetPrice,
                    IsTriggered = pa.IsTriggered,
                    CreatedAt = pa.CreatedAt
                };
            }).ToList();
        }

        public async Task CreateAlertAsync(string userId, CreatePriceAlertDto dto)
        {
            var alert = new PriceAlert
            {
                UserId = userId,
                ProductId = dto.ProductId,
                TargetPrice = dto.TargetPrice,
                IsTriggered = false
            };
            await _alertRepository.AddAlertAsync(alert);
        }

        public async Task DeleteAlertAsync(long alertId, string userId)
        {
            await _alertRepository.DeleteAlertAsync(alertId, userId);
        }
    }
}