using System.ComponentModel.DataAnnotations;

namespace Masloohak.Core.DTOs
{
    public class TokenRequestDto
    {
        [Required]
        public string RefreshToken { get; set; } = string.Empty;
    }
}