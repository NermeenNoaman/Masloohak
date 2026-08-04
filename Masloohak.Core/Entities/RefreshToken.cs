using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Masloohak.Core.Entities
{
    public class RefreshToken
    {
        [Key]
        public int Id { get; set; }

        [Required]
        public string Token { get; set; } = string.Empty;

        [Required]
        public string UserId { get; set; } = string.Empty;

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [Required]
        public DateTime ExpiresAt { get; set; }

        public bool IsUsed { get; set; }

        public bool IsRevoked { get; set; }

        // Smart check to verify if the token has already expired
        public bool IsExpired => DateTime.UtcNow >= ExpiresAt;

        // Verify if the token is currently valid and usable
        public bool IsActive => !IsUsed && !IsRevoked && !IsExpired;
    }
}