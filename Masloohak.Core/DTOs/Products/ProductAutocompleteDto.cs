using System;
using System.Collections.Generic;
using Masloohak.Core.Entities;

namespace Masloohak.Core.DTOs.Products
{
    public class ProductAutocompleteDto
    {
        public int ProductId { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string? Brand { get; set; }
    }

    public class ProductCardResponseDto
    {
        public int ProductId { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string? Brand { get; set; }
        public string? ImageUrl { get; set; }
        public decimal LowestPrice { get; set; }
        public int AvailableStoresCount { get; set; }
        public string RecommendationStatus { get; set; } = string.Empty;

        public string? StoreName { get; set; }
        public string? StoreLogo { get; set; }
        public decimal? DiscountPercentage { get; set; }
        public decimal? MoneySavedAmount { get; set; }

        // NEW: user-specific, computed on every request from Favorites + the current authenticated
        // user's id. Never persisted on Product. False for anonymous users.
        public bool IsFavourite { get; set; }
    }

    public class ProductDetailsResponseDto
    {
        public int ProductId { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string? Brand { get; set; }
        public string? ModelNumber { get; set; }
        public string CategoryName { get; set; } = string.Empty;
        public string? FeatureEn { get; set; }
        public string? FeatureAr { get; set; }
        public string Summary { get; set; } = string.Empty;
        public string? ImageUrl { get; set; }
        public decimal LowestPrice { get; set; }
        public int AvailableStoresCount { get; set; }
        public string RecommendationStatus { get; set; } = string.Empty;

        public CheapestStoreSummaryDto? CheapestStore { get; set; }
        public IEnumerable<StoreOfferDetailDto> StoreOffers { get; set; } = new List<StoreOfferDetailDto>();
        public Dictionary<string, string> Features { get; set; } = new();

        // Not added here: the Product Details page already has a dedicated, correctly-working
        // favorite flow via GET /api/favorites/check/{productId} (see PART 6/7 of the request) -
        // left untouched intentionally.
    }

    public class CheapestStoreSummaryDto
    {
        public string StoreName { get; set; } = string.Empty;
        public string StoreLogo { get; set; } = string.Empty;
        public decimal CurrentPrice { get; set; }
        public string OriginalUrl { get; set; } = string.Empty;
        public string AffiliateUrl { get; set; } = string.Empty;
    }

    public class StoreOfferDetailDto
    {
        public int StoreProductId { get; set; }
        public int StoreId { get; set; }
        public string StoreName { get; set; } = string.Empty;
        public string StoreLogo { get; set; } = string.Empty;
        public string? ImageUrl { get; set; }
        public decimal CurrentPrice { get; set; }
        public string OriginalUrl { get; set; } = string.Empty;
        public string AffiliateUrl { get; set; } = string.Empty;
        public DateTime? LastUpdated { get; set; }
        public decimal DifferenceFromCheapest { get; set; }
    }

    public class PriceHistoryPointDto
    {
        public DateTime Date { get; set; }
        public decimal Price { get; set; }
    }

    public class PriceHistoryResponseDto
    {
        public int ProductId { get; set; }
        public int StoreId { get; set; }
        public string Range { get; set; } = string.Empty;
        public string Currency { get; set; } = string.Empty;
        public decimal Current { get; set; }
        public decimal? Lowest { get; set; }
        public decimal? Highest { get; set; }
        public decimal? Average { get; set; }
        public IEnumerable<PriceHistoryPointDto> Data { get; set; } = new List<PriceHistoryPointDto>();
    }

    public enum PriceHistoryRequestStatus
    {
        Success,
        ProductNotFound,
        StoreNotAssociatedWithProduct,
        InvalidRange
    }

    public class PriceHistoryResult
    {
        public PriceHistoryRequestStatus Status { get; set; }
        public PriceHistoryResponseDto? Data { get; set; }
        public string? ErrorMessage { get; set; }

        public static PriceHistoryResult Success(PriceHistoryResponseDto data) =>
            new() { Status = PriceHistoryRequestStatus.Success, Data = data };

        public static PriceHistoryResult Fail(PriceHistoryRequestStatus status, string message) =>
            new() { Status = status, ErrorMessage = message };
    }

    public class PriceHistoryStatsResult
    {
        public decimal? Lowest { get; set; }
        public decimal? Highest { get; set; }
        public decimal? Average { get; set; }
        public IEnumerable<PriceHistory> Points { get; set; } = new List<PriceHistory>();
    }
}