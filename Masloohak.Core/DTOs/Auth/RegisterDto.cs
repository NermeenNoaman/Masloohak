using System.ComponentModel.DataAnnotations;

namespace Masloohak.Core.DTOs
{
    public class RegisterDto
    {
        [Required]
        public string FullName { get; set; } = string.Empty;

        [Required]
        [EmailAddress]
        public string Email { get; set; } = string.Empty;

        [Required]
        public string Phone { get; set; } = string.Empty; // Note: Named "Phone" to fix your mapping error

        [Required]
        [MinLength(6)]
        public string Password { get; set; } = string.Empty;
    }
}