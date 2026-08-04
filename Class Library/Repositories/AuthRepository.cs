using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;

namespace Masloohak.Infrastructure.Repositories
{
    public class AuthRepository : IAuthRepository
    {
        private readonly MasloohakDbContext _context;

        // Injecting the DbContext into the repository constructor
        public AuthRepository(MasloohakDbContext context)
        {
            _context = context;
        }

        // 1. Save a newly generated refresh token to the database
        public async Task SaveRefreshTokenAsync(RefreshToken token)
        {
            await _context.RefreshTokens.AddAsync(token);
            await _context.SaveChangesAsync();
        }

        // 2. Retrieve a refresh token from the database to check its status and validity
        public async Task<RefreshToken?> GetRefreshTokenAsync(string token)
        {
            return await _context.RefreshTokens
                .FirstOrDefaultAsync(t => t.Token == token);
        }

        // 3. Revoke a refresh token by marking it as revoked (Crucial step for the Logout process)
        public async Task RevokeRefreshTokenAsync(string token)
        {
            var storedToken = await _context.RefreshTokens
                .FirstOrDefaultAsync(t => t.Token == token);

            if (storedToken != null)
            {
                storedToken.IsRevoked = true;
                _context.RefreshTokens.Update(storedToken);
                await _context.SaveChangesAsync();
            }
        }

        // 4. Revoke every active (not already revoked) refresh token for a given user.
        public async Task RevokeAllUserTokensAsync(string userId)
        {
            var activeTokens = await _context.RefreshTokens
                .Where(t => t.UserId == userId && !t.IsRevoked)
                .ToListAsync();

            if (activeTokens.Count == 0)
                return;

            foreach (var token in activeTokens)
            {
                token.IsRevoked = true;
            }

            _context.RefreshTokens.UpdateRange(activeTokens);
            await _context.SaveChangesAsync();
        }

        // 5. Retrieve user by ID if required by interface definitions
        public async Task<ApplicationUser?> GetUserByIdAsync(string userId)
        {
            return await _context.Users.FindAsync(userId);
        }
    }
}