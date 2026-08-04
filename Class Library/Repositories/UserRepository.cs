using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Masloohak.Infrastructure.Repositories
{
    public class UserRepository : IUserRepository
    {
        private readonly MasloohakDbContext _context;

        public UserRepository(MasloohakDbContext context)
        {
            _context = context;
        }

        public async Task<IEnumerable<ApplicationUser>> GetAllUsersAsync(string? searchEmail)
        {
            var query = _context.Users.AsQueryable();

            if (!string.IsNullOrWhiteSpace(searchEmail))
            {
                query = query.Where(u => u.Email != null && u.Email.Contains(searchEmail));
            }

            return await query.ToListAsync();
        }

        public async Task<ApplicationUser?> GetUserByIdAsync(string userId)
        {
            return await _context.Users.FindAsync(userId);
        }

        public async Task<bool> UpdateUserAsync(ApplicationUser user)
        {
            _context.Users.Update(user);
            return await _context.SaveChangesAsync() > 0;
        }
    }
}