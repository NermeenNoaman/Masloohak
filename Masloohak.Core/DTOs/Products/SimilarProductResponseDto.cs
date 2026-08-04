namespace Masloohak.Core.DTOs.Products
{
    public class SimilarProductResponseDto
    {
        public int ProductId { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string? Brand { get; set; }
        public string? ImageUrl { get; set; }
        public decimal LowestPrice { get; set; }
        public int AvailableStoresCount { get; set; }
        public string RecommendationStatus { get; set; } = string.Empty;
        public double SimilarityScore { get; set; }

        // NEW: same computed-per-request semantics as ProductCardResponseDto.IsFavourite.
        // Similar Products renders as product cards too, so the heart state must be consistent here.
        public bool IsFavourite { get; set; }
    }
}