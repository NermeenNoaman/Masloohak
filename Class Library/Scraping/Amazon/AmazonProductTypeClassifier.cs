namespace Class_Library.Scraping.Amazon
{
    /// <summary>
    /// Conservative, title-only classifier used to keep only genuine Split Air Conditioners
    /// active in the catalog. "Conservative" means: if there isn't clear, unambiguous evidence
    /// the product is a non-Split type, it is NEVER classified as non-Split. Any explicit
    /// mention of "split"/"سبليت"/"اسبيلت" anywhere in the checked text always wins and
    /// short-circuits classification as non-Split, even if a non-Split keyword also happens to
    /// appear.
    ///
    /// This class only classifies based on title text. It never touches the database and never
    /// decides what to DO with the classification - callers decide that.
    /// </summary>
    public static class AmazonProductTypeClassifier
    {
        // If ANY of these appear in the title, the product is treated as an unambiguous Split AC
        // and is NEVER classified as non-Split, regardless of anything else in the title.
        private static readonly string[] SplitIndicators =
        {
            "split",
            "سبليت",
            "اسبيلت",
        };

        // Non-Split AC type indicators, per the client-provided examples. Deliberately narrow -
        // only these specific phrases are matched, to avoid false positives.
        private static readonly string[] NonSplitIndicators =
        {
            // English
            "window air conditioner",
            "window ac",
            "window a/c",
            "portable air conditioner",
            "portable ac",
            "portable a/c",
            "floor standing air conditioner",
            "floor standing ac",
            "cassette air conditioner",
            "cassette ac",
            "tower air conditioner",
            "tower ac",
            // Arabic
            "مكيف شباك",
            "مكيف نافذة",
            "مكيف محمول",
            "مكيف أرضي",
            "مكيف كاسيت",
            "مكيف برجي",
        };

        /// <summary>
        /// Returns true only when the title contains clear, unambiguous evidence of a non-Split
        /// AC type AND does not also contain any Split indicator. Returns false (i.e. "treat as
        /// possibly Split, don't touch it") whenever the title is missing or ambiguous - this
        /// method is intentionally biased toward NOT flagging a product.
        /// </summary>
        public static bool IsDefinitelyNonSplitAc(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
                return false; // no evidence at all -> conservative -> not non-Split

            string lower = title.ToLowerInvariant();

            foreach (var splitWord in SplitIndicators)
            {
                if (lower.Contains(splitWord.ToLowerInvariant()))
                    return false; // explicit Split evidence present -> never non-Split
            }

            foreach (var indicator in NonSplitIndicators)
            {
                if (lower.Contains(indicator.ToLowerInvariant()))
                    return true;
            }

            return false; // no clear evidence either way -> conservative -> not non-Split
        }

        /// <summary>
        /// Language-aware overload: checks BOTH the English and Arabic name fields (when
        /// available) and classifies as non-Split if EITHER one independently shows clear
        /// non-Split evidence. Still fully conservative per-field: a null/empty/ambiguous field
        /// contributes nothing, and an explicit Split mention in either field still short-
        /// circuits that field's own check to false via the single-string method above. This
        /// only ever ADDS evidence toward non-Split - it never suppresses a clear signal found
        /// in one field just because the other field is empty or ambiguous.
        /// </summary>
        public static bool IsDefinitelyNonSplitAc(string? titleEn, string? titleAr)
        {
            return IsDefinitelyNonSplitAc(titleEn) || IsDefinitelyNonSplitAc(titleAr);
        }
    }
}