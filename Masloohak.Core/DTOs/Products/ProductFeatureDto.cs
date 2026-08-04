using System.Collections.Generic;

namespace Masloohak.Core.DTOs.Products
{
    /// <summary>
    /// One normalized product feature. `Key` is a stable machine identifier (e.g. "CoolingCapacity")
    /// the frontend can use for icons/ordering; `Label` is the display text (localized per `lang`);
    /// `Value` is the actual data, taken from the source verbatim (never translated).
    /// </summary>
    public class ProductFeatureDto
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    public class ProductFeaturesResponseDto
    {
        public int ProductId { get; set; }

        /// Deliberately NOT a fixed schema - only the features that were actually found for this
        /// specific product are included. Can be an empty list, never null, never throws.
        public List<ProductFeatureDto> Features { get; set; } = new();
    }
}