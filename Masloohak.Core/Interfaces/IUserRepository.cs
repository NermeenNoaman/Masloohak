using Masloohak.Core.Entities;

namespace Masloohak.Core.Interfaces
{
    public interface IUserRepository
    {
        Task<IEnumerable<ApplicationUser>> GetAllUsersAsync(string? searchEmail);
        Task<ApplicationUser?> GetUserByIdAsync(string userId);
        Task<bool> UpdateUserAsync(ApplicationUser user);
    }
}