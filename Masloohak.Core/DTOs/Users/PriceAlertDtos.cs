using System;
using System.ComponentModel.DataAnnotations;

namespace Masloohak.Core.DTOs.Users
{
    public class CreatePriceAlertDto
    {
        [Required]
        public int ProductId { get; set; }

        [Required]
        [Range(0.01, double.MaxValue, ErrorMessage = "Target price must be greater than zero.")]
        public decimal TargetPrice { get; set; }
    }

    public class PriceAlertResponseDto
    {
        public long AlertId { get; set; }
        public int ProductId { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string? ProductImageUrl { get; set; }
        public decimal TargetPrice { get; set; }
        public bool IsTriggered { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}