using Masloohak.Core.DTOs;

namespace Masloohak.Core.Interfaces
{
    public interface IUserService
    {
        Task<IEnumerable<UserDto>> GetUsersAsync(string? searchEmail);
        Task<bool> SetUserActiveStatusAsync(string userId, bool isActive);
    }
}