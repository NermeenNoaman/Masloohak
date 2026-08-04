using Masloohak.Core.DTOs;
using Masloohak.Core.Interfaces;

namespace Masloohak.Infrastructure.Services
{
    public class UserService : IUserService
    {
        private readonly IUserRepository _userRepository;

        public UserService(IUserRepository userRepository)
        {
            _userRepository = userRepository;
        }

        public async Task<IEnumerable<UserDto>> GetUsersAsync(string? searchEmail)
        {
            var users = await _userRepository.GetAllUsersAsync(searchEmail);

            return users.Select(u => new UserDto
            {
                UserId = u.Id,
                FullName = u.FullName,
                Email = u.Email ?? string.Empty,
                IsActive = u.IsActive
            });
        }

        public async Task<bool> SetUserActiveStatusAsync(string userId, bool isActive)
        {
            var user = await _userRepository.GetUserByIdAsync(userId);
            if (user == null)
                return false;

            user.IsActive = isActive;
            return await _userRepository.UpdateUserAsync(user);
        }
    }
}