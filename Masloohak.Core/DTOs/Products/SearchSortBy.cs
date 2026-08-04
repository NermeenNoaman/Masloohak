using System.Collections.Generic;

namespace Masloohak.Core.DTOs.Products
{
    public enum SearchSortBy
    {
        Relevance = 0, // Default
        PriceLowToHigh = 1,
        PriceHighToLow = 2,
        Popularity = 3,
        Newest = 4
    }

    public class ProductSearchRequestDto
    {
        public string? Query { get; set; }
        public int? CategoryId { get; set; }
        public List<string>? Brands { get; set; }
        public List<int>? StoreIds { get; set; }
        public decimal? MinPrice { get; set; }
        public decimal? MaxPrice { get; set; }

        public SearchSortBy SortBy { get; set; } = SearchSortBy.Relevance;
        public int PageNumber { get; set; } = 1;
        public int PageSize { get; set; } = 20;
    }

    public class FilterOptionsResponseDto
    {
        public IEnumerable<CategoryFilterDto> Categories { get; set; } = new List<CategoryFilterDto>();
        public IEnumerable<StoreFilterDto> Stores { get; set; } = new List<StoreFilterDto>();
        public IEnumerable<string> Brands { get; set; } = new List<string>();
    }

    public class CategoryFilterDto
    {
        public int CategoryId { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    public class StoreFilterDto
    {
        public int StoreId { get; set; }
        public string StoreName { get; set; } = string.Empty;
    }
}