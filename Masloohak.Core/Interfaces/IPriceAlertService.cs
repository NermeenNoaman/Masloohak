using System.Collections.Generic;
using System.Threading.Tasks;
using Masloohak.Core.DTOs.Users;

namespace Masloohak.Core.Interfaces
{
    public interface IPriceAlertService
    {
        Task<IEnumerable<PriceAlertResponseDto>> GetUserAlertsAsync(string userId, string lang = "en");
        Task CreateAlertAsync(string userId, CreatePriceAlertDto dto);
        Task DeleteAlertAsync(long alertId, string userId);
    }
}