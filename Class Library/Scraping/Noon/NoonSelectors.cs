namespace Class_Library.Scraping.Noon
{
    /// <summary>
    /// Raw data pulled out of a single Noon search-results "card" (the
    /// <c>div[data-qa='plp-product-box']</c> block), before any DB mapping happens.
    /// Kept as a plain POCO so NoonDiscoveryService's parsing code and its DB-mapping
    /// code stay decoupled - if Noon changes its markup, only the parsing side needs
    /// to change, not the rest of the job.
    /// </summary>
    public class NoonRawProduct
    {
        public string? ProductCode { get; set; }   // e.g. "N70368989V" - the segment before "/p/" in the URL. Noon's rough equivalent of an Amazon ASIN.
        public string? Title { get; set; }         // full title/spec string, taken from the h2's "title" attribute (it's usually longer/more complete than the visible truncated text)
        public string? Url { get; set; }
        public decimal Price { get; set; }
    }

    /// <summary>
    /// Centralizes every CSS/XPath selector and regex this scraper depends on, so that
    /// when Noon changes its markup (their class names are hashed/build-specific, e.g.
    /// "_title_i1yaq_19", and WILL change on every frontend deploy) there is exactly one
    /// place to update. Everything here is keyed off "data-qa" attributes wherever Noon
    /// exposes one, since those are far more stable than the hashed class names.
    /// </summary>
    public static class NoonSelectors
    {
        // Search results page (PLP = Product List Page)
        public const string ProductCardXPath = "//div[@data-qa='plp-product-box']";
        public const string ProductNameXPath = ".//h2[@data-qa='plp-product-box-name']";
        public const string ProductPriceContainerXPath = ".//div[@data-qa='plp-product-box-price']";
        // Inside the price container, the actual numeric amount is the deepest <strong>;
        // the currency symbol lives in a sibling <span> we deliberately ignore.
        public const string ProductPriceAmountXPath = ".//strong";
        public const string ProductLinkXPath = ".//a[@href]";

        // Product code inside a PLP/PDP url, e.g.
        // ".../split-ac-.../N70368989V/p/o?ref=..." -> "N70368989V"
        // ".../split-ac-.../N70199696V/p?o=ab1b5802b16190ab"          -> "N70199696V"
        public const string ProductCodeUrlPattern = @"/([A-Z][A-Z0-9]{6,})/p/?";

        // A "model number"-looking token inside a free-text title, e.g. "TH-LX12CHK",
        // "NS182C2", "N70199696V". Deliberately permissive (mixed letters/digits with at
        // least one dash or 3+ digits) since Noon has no dedicated model field on the
        // card - this is a best-effort fallback only, per the client's instructions.
        public const string ModelNumberGuessPattern = @"\b[A-Z]{1,4}[-]?[A-Z0-9]{2,}\d{2,}[A-Z0-9]*\b";
    }
}