using System;

namespace Masloohak.Core.DTOs.Users
{
    public class FavoriteResponseDto
    {
        public long FavoriteId { get; set; }
        public int ProductId { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string? Brand { get; set; }
        public string? ImageUrl { get; set; }
        public decimal LowestPrice { get; set; }
        public string RecommendationStatus { get; set; } = string.Empty;
        public DateTime BookmarkedAt { get; set; }
    }
}