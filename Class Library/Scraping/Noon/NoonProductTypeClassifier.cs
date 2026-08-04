using System;

namespace Masloohak.Infrastructure.Scraping.Noon
{
    /// <summary>
    /// NEW: pure text classifier used ONLY to decide whether a Noon product's title describes a
    /// genuine Split air conditioner, or a different AC type the client does not want kept
    /// active (Window, Portable, Floor Standing, Cassette, Tower, etc.).
    ///
    /// Deliberately a standalone, stateless helper with no HTTP/DB/selector dependencies, so it
    /// can be called identically from NoonDiscoveryService (title from the search card) and
    /// NoonUpdateDetailsService (title from the detail page) without touching either service's
    /// existing extraction logic (image, Arabic name, brand, model, specs are all untouched).
    ///
    /// Conservative by design: a title is only classified as "non-Split" when it contains one of
    /// the known non-Split keywords below (English or Arabic). Any title that doesn't match one
    /// of those - including a title that doesn't explicitly say "Split" at all - is treated as
    /// Split (left active), since Discovery's own search keywords already target Split ACs and
    /// this avoids accidentally deactivating a genuine Split product due to an incomplete
    /// keyword list.
    /// </summary>
    public static class NoonProductTypeClassifier
    {
        // Substring match, case-insensitive. English and Arabic both occur depending on which
        // Noon locale page/title was fetched.
        private static readonly string[] NonSplitKeywords = new[]
        {
            // English
            "window",
            "portable",
            "floor standing",
            "floor-standing",
            "cassette",
            "tower",

            // Arabic
            "شباك",   // window
            "نافذة",  // window
            "محمول",  // portable
            "ارضي",   // floor standing (no hamza)
            "أرضي",   // floor standing (with hamza)
            "كاسيت",  // cassette
            "برجي",   // tower
        };

        public static bool IsSplitAirConditioner(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
                return true; // nothing to judge from - never deactivate on missing/empty title alone

            foreach (var keyword in NonSplitKeywords)
            {
                if (title.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }
    }
}