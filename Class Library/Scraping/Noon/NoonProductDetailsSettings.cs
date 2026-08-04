namespace Masloohak.Infrastructure.Scraping.Noon
{
    // Bound from the "NoonProductDetails" section of appsettings.json (add it if missing).
    public class NoonProductDetailsSettings
    {
        public int BatchSize { get; set; } = 100;

        // Total cap on products processed (success + failure) in a single run.
        // 0 or negative = no cap, process everything pending (old behavior).
        public int MaxProductsPerRun { get; set; } = 100;
    }
}