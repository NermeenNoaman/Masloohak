using System.ComponentModel.DataAnnotations;

namespace Masloohak.API.DTOs.Auth
{
    // DTO used to capture the secure OAuth verification token from Google
    public class GoogleLoginDto
    {
        [Required(ErrorMessage = "Google ID Token is required")]
        public string IdToken { get; set; } = string.Empty;
    }
}