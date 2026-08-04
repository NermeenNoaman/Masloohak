using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;

namespace Masloohak.Infrastructure.Repositories
{
    public class PriceAlertRepository : IPriceAlertRepository
    {
        private readonly MasloohakDbContext _context;

        public PriceAlertRepository(MasloohakDbContext context)
        {
            _context = context;
        }

        public async Task<IEnumerable<PriceAlert>> GetUserAlertsAsync(string userId)
        {
            return await _context.PriceAlerts
                .Include(pa => pa.Product)
                    .ThenInclude(p => p.StoreProducts)
                        .ThenInclude(sp => sp.Store)
                .Where(pa => pa.UserId == userId)
                .OrderByDescending(pa => pa.CreatedAt)
                .ToListAsync();
        }

        public async Task<PriceAlert?> GetByIdAsync(long alertId)
        {
            return await _context.PriceAlerts.FindAsync(alertId);
        }

        public async Task AddAlertAsync(PriceAlert alert)
        {
            await _context.PriceAlerts.AddAsync(alert);
            await _context.SaveChangesAsync();
        }

        public async Task DeleteAlertAsync(long alertId, string userId)
        {
            var alert = await _context.PriceAlerts
                .FirstOrDefaultAsync(pa => pa.AlertId == alertId && pa.UserId == userId);

            if (alert != null)
            {
                _context.PriceAlerts.Remove(alert);
                await _context.SaveChangesAsync();
            }
        }

        public async Task<IEnumerable<PriceAlert>> GetActiveUntriggeredAlertsAsync()
        {
            return await _context.PriceAlerts
                .Include(pa => pa.Product)
                    .ThenInclude(p => p.StoreProducts)
                .Where(pa => !pa.IsTriggered)
                .ToListAsync();
        }

        public async Task MarkAlertAsTriggeredAsync(long alertId)
        {
            var alert = await _context.PriceAlerts.FindAsync(alertId);
            if (alert != null)
            {
                alert.IsTriggered = true;
                _context.PriceAlerts.Update(alert);
                await _context.SaveChangesAsync();
            }
        }
    }
}