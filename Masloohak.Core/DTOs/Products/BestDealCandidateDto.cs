namespace Masloohak.Core.DTOs.Products
{
    // ================================================================
    // Lightweight repository-result projections (not public API shapes) used only to move data from
    // ProductRepository -> ProductService for the Best Deals / Popular calculations, without pulling
    // full tracked Product/StoreProduct/PriceHistory entity graphs.
    // ================================================================

    // CHANGED (Best Deals performance fix): replaces the old BestDealCandidateDto +
    // PriceHistoryPointRaw + in-memory drop calculation for Best Deals. PreviousPrice /
    // PriceDropAmount / PriceDropPercentage and the "best offer per product" selection are now all
    // computed IN SQL (see ProductRepository.GetRankedBestDealsPageAsync). This DTO carries the
    // already-ranked, already-paged result straight out of the database - one row per product, for
    // exactly the requested page. The old PriceHistoryPointRaw / BestDealCandidateDto types are
    // removed along with the C# recent-history batch fetch they supported - no longer needed now
    // that PreviousPrice is resolved in SQL. GetHistoricalPriceStatsForStoreProductsAsync (optional
    // Min/Max/Avg metrics) is unchanged and uses its own tuple return type, not this DTO.
    public class BestDealRankedCandidateDto
    {
        public int StoreProductId { get; set; }
        public int ProductId { get; set; }
        public string ProductNameEn { get; set; } = string.Empty;
        public string ProductNameAr { get; set; } = string.Empty;
        public string? Brand { get; set; }
        public string? ImageUrl { get; set; }
        public decimal CurrentPrice { get; set; }
        public decimal PreviousPrice { get; set; }
        public decimal PriceDropAmount { get; set; }
        public decimal PriceDropPercentage { get; set; }
        public int StoreId { get; set; }
        public string StoreName { get; set; } = string.Empty;
        public string? StoreLogoUrl { get; set; }
    }

    // ================================================================
    // Popular Products support. One row per PRODUCT (not per store offer), carrying its
    // cheapest active offer plus the raw click count needed to compute PopularScore. Produced by a
    // single grouped SQL query (see ProductRepository.GetActiveProductCandidatesForPopularAsync) -
    // never a full Product/StoreProducts/Store/Category entity graph for the whole catalog.
    // ================================================================
    public class PopularProductCandidateDto
    {
        public int ProductId { get; set; }
        public string ProductNameEn { get; set; } = string.Empty;
        public string ProductNameAr { get; set; } = string.Empty;
        public string? Brand { get; set; }
        public string? ImageUrl { get; set; }
        public decimal CurrentPrice { get; set; }
        public int AvailableStoresCount { get; set; }
        public int StoreId { get; set; }
        public string StoreName { get; set; } = string.Empty;
        public string? StoreLogoUrl { get; set; }

        // Raw click count for this product (StoreProduct-independent), aggregated at the SQL level.
        public int ClickCount { get; set; }
    }

    // ================================================================
    // Public response for GET /api/products/best-deals
    // ================================================================
    public class BestDealResponseDto
    {
        public int ProductId { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string? Brand { get; set; }
        public string? ImageUrl { get; set; }

        public decimal CurrentPrice { get; set; }
        public decimal PreviousPrice { get; set; }
        public decimal PriceDropAmount { get; set; }
        public decimal PriceDropPercentage { get; set; }

        public int StoreId { get; set; }
        public string StoreName { get; set; } = string.Empty;
        public string Currency { get; set; } = string.Empty;

        // Store logo URL, populated from Store.LogoUrl - same field the Popular Products API
        // already exposes as ProductCardResponseDto.StoreLogo, no new DB column involved.
        public string? StoreLogoUrl { get; set; }

        // Same computed-per-request semantics as ProductCardResponseDto.IsFavourite - never persisted.
        public bool IsFavourite { get; set; }

        // Optional historical metrics. Never used to define what counts as a deal - the deal itself
        // is always previousPrice -> currentPrice, computed in SQL now (see repository).
        public decimal? LowestHistoricalPrice { get; set; }
        public decimal? HighestHistoricalPrice { get; set; }
        public decimal? AverageHistoricalPrice { get; set; }
    }
}