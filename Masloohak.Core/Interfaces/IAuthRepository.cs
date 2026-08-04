using System.Threading.Tasks;
using Masloohak.Core.Entities; // Ensure this matches your RefreshToken entity namespace

namespace Masloohak.Core.Interfaces
{
    public interface IAuthRepository
    {
        // Core method to securely save a newly generated refresh token into the database
        Task SaveRefreshTokenAsync(RefreshToken token);

        // Retrieve and validate a refresh token from the database to check its status
        Task<RefreshToken?> GetRefreshTokenAsync(string token);

        // Revoke a specific refresh token (used primarily during the Logout operation)
        Task RevokeRefreshTokenAsync(string token);

        // NEW: Revoke ALL refresh tokens belonging to a specific user.
        // Used for:
        //   1) Refresh-token reuse detection (a stolen/replayed token was presented -> kill every session)
        //   2) Forcing logout on all other devices after ChangePassword / ResetPassword
        Task RevokeAllUserTokensAsync(string userId);

        Task<ApplicationUser?> GetUserByIdAsync(string userId);
    }
}