using System.Collections.Generic;
using System.Threading.Tasks;
using Masloohak.Core.Entities;

namespace Masloohak.Core.Interfaces
{
    public interface IPriceAlertRepository
    {
        Task<IEnumerable<PriceAlert>> GetUserAlertsAsync(string userId);
        Task<PriceAlert?> GetByIdAsync(long alertId);
        Task AddAlertAsync(PriceAlert alert);
        Task DeleteAlertAsync(long alertId, string userId);
        Task<IEnumerable<PriceAlert>> GetActiveUntriggeredAlertsAsync();
        Task MarkAlertAsTriggeredAsync(long alertId);
    }
}