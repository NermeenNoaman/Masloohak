using System.ComponentModel.DataAnnotations;

namespace Masloohak.API.DTOs.Auth
{
    // DTO to capture the email when a user triggers password recovery
    public class ForgotPasswordDto
    {
        [Required]
        [EmailAddress]
        public string Email { get; set; } = string.Empty;
    }
}