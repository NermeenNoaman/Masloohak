using System.Collections.Generic;

namespace Class_Library.Scraping.Noon
{
    // Bound from the "NoonDiscovery" section of appsettings.json.
    // Mirrors AmazonDiscoverySettings exactly - defaults here are only a safety net for
    // local/dev environments that haven't added the section yet. The primary source of
    // truth is configuration, not this class.
    public class NoonDiscoverySettings
    {
        public int MaxPagesPerKeyword { get; set; } = 20;
        public decimal MinimumPrice { get; set; } = 999m;
        public List<string> SearchKeywords { get; set; } = new()
        {
            "split air conditioner",
            "مكيف سبليت",
            "مكيف اسبيلت جداري",
            "split inverter air conditioner",
            "مكيف سبليت انفرتر",
        };
    }
}