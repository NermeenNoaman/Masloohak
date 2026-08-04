using System;
using System.Collections.Generic;
using System.Linq;

namespace Masloohak.Infrastructure.Utils
{
    /// <summary>
    /// Shared helper for splitting free-text search input into tokens.
    /// Used by ProductRepository (search matching) and SimilarProductService
    /// (name/specs token-overlap scoring) so both places tokenize consistently.
    /// </summary>
    public static class SearchTextHelper
    {
        private static readonly char[] Separators =
            { ' ', ',', '.', '-', '_', '(', ')', '/', '\\', '|', '+', '"', '\'' };

        public static List<string> Tokenize(string? input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return new List<string>();

            return input
                .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 1)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static HashSet<string> TokenizeToSet(string? input)
        {
            return new HashSet<string>(Tokenize(input), StringComparer.OrdinalIgnoreCase);
        }

        // ================================================================
        // NEW: autocomplete-only helpers. Nothing above this line changed,
        // so /api/products/search and SimilarProductService are unaffected.
        // ================================================================

        /// <summary>
        /// Finds adjacent "number + word" (or "word + number") phrases that literally occur in the
        /// given text, e.g. "18000 BTU" inside "... 18000 BTU Cooling ...". Used by the autocomplete
        /// suggestion builder to surface real specification phrases without inventing values that
        /// don't actually appear in the source text (Specs / ProductName).
        /// Splits on whitespace only (not the full Separators list) so the extracted phrase preserves
        /// the exact wording/casing as stored in the database.
        /// </summary>
        public static List<string> ExtractAdjacentSpecPhrases(string? text, int maxPhrases = 5)
        {
            var phrases = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
                return phrases;

            var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < words.Length - 1 && phrases.Count < maxPhrases; i++)
            {
                var current = words[i];
                var next = words[i + 1];

                bool currentIsNumeric = IsNumericToken(current);
                bool nextIsNumeric = IsNumericToken(next);
                bool currentIsWord = !currentIsNumeric && current.Length is >= 1 and <= 12 && current.All(char.IsLetter);
                bool nextIsWord = !nextIsNumeric && next.Length is >= 1 and <= 12 && next.All(char.IsLetter);

                if (currentIsNumeric && nextIsWord)
                    phrases.Add($"{current} {next}");
                else if (currentIsWord && nextIsNumeric)
                    phrases.Add($"{current} {next}");
            }

            return phrases.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static bool IsNumericToken(string token)
        {
            var trimmed = token.Trim(',', '.', ';', ':');
            return trimmed.Length > 0 && trimmed.All(c => char.IsDigit(c) || c == '.');
        }

        // Curated, conservative vocabulary of well-known technical/attribute words that legitimately
        // stand alone as a specification (e.g. "Inverter", "WiFi") without needing an adjacent number.
        // IMPORTANT: a word from this list is only ever suggested if it is found VERBATIM (whole-word,
        // case-insensitive) inside that specific product's own Specs/ProductName text. This list only
        // decides which literal, already-present words are "spec-worthy" vs. filler (e.g. "with",
        // "and") - it never invents or translates a value that isn't already in the data.
        private static readonly HashSet<string> KnownSpecKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "Inverter", "WiFi", "Smart", "Digital", "Dual", "Turbo",
            "BTU", "Ton", "HP", "kW", "Hot", "Cold", "4K", "HD", "LED", "OLED", "QLED",
            "NFC", "Bluetooth", "5G", "4G", "USB",
            // Arabic equivalents actually seen in Specs/ProductNameAr
            "انفرتر", "ذكي", "تبريد", "تدفئة", "ديجيتال"
        };

        public static List<string> ExtractKnownSpecKeywords(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return new List<string>();

            var words = text.Split(Separators, StringSplitOptions.RemoveEmptyEntries);

            return words
                .Where(w => KnownSpecKeywords.Contains(w))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }
}