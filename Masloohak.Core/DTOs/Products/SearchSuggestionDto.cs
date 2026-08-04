namespace Masloohak.Core.DTOs.Products
{
    /// <summary>
    /// A reusable search phrase suggested by autocomplete (e.g. "Gree", "Gree Air Conditioners",
    /// "Gree 18000 BTU") - NOT a product. Clicking one should populate the search box with Text and
    /// trigger GET /api/products/search?query={Text} (see Frontend Integration Notes).
    /// </summary>
    public class SearchSuggestionDto
    {
        public string Text { get; set; } = string.Empty;

        /// One of: "Brand", "Model", "Brand+Category", "Brand+Specification"
        public string Type { get; set; } = string.Empty;
    }
}