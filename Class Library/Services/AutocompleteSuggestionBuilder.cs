using System;
using System.Collections.Generic;
using System.Linq;
using Masloohak.Core.DTOs.Products;
using Masloohak.Core.Entities;
using Masloohak.Infrastructure.Utils;

namespace Masloohak.Infrastructure.Services
{
    /// <summary>
    /// Builds ranked, deduplicated search-suggestion phrases (Brand / Model / Brand+Category /
    /// Brand+Specification) out of a relevance-filtered candidate pool of products.
    /// Split out of ProductService to keep the scoring/extraction logic isolated.
    ///
    /// Brand-authority rule: Product.Brand is the only field ever used to produce a "Brand"
    /// suggestion. Words extracted from ProductNameAr/ProductNameEn are only ever used for the
    /// Brand+Specification phrases (co-occurring literally in that text), never promoted to Brand.
    /// </summary>
    internal static class AutocompleteSuggestionBuilder
    {
        // Score tiers per the requested ranking: exact brand > exact model > brand+category >
        // brand+specification > starts-with > partial match. Popularity is only ever added afterwards
        // as a small fractional boost, so it can break ties within a tier but never promote a
        // suggestion into a higher tier.
        private const double ScoreExactBrand = 1000;
        private const double ScoreExactModel = 950;
        private const double ScoreBrandStartsWith = 850;
        private const double ScoreModelPartial = 700;
        private const double ScoreBrandPartial = 650;
        private const double ScoreBrandCategory = 500;
        private const double ScoreBrandSpecMatchesQuery = 460;
        private const double ScoreBrandSpec = 400;

        private const double MaxPopularityBoost = 20.0; // capped so it can never cross a tier

        private class SuggestionCandidate
        {
            public string Text = string.Empty;
            public string Type = string.Empty;
            public double Score;
            public HashSet<int> SupportingProductIds = new();
        }

        public static List<SearchSuggestionDto> Build(
            string trimmedQuery,
            List<string> tokens,
            IEnumerable<Product> candidates,
            IReadOnlyDictionary<int, int> clickCounts,
            string lang,
            int limit)
        {
            var byNormalizedText = new Dictionary<string, SuggestionCandidate>(StringComparer.OrdinalIgnoreCase);

            void AddOrMerge(string text, string type, double score, int productId)
            {
                var normalized = NormalizeForDedup(text);
                if (string.IsNullOrEmpty(normalized))
                    return;

                if (!byNormalizedText.TryGetValue(normalized, out var existing))
                {
                    existing = new SuggestionCandidate { Text = text.Trim(), Type = type, Score = score };
                    byNormalizedText[normalized] = existing;
                }
                else if (score > existing.Score)
                {
                    existing.Text = text.Trim();
                    existing.Type = type;
                    existing.Score = score;
                }

                existing.SupportingProductIds.Add(productId);
            }

            foreach (var product in candidates)
            {
                bool isExactBrand = !string.IsNullOrEmpty(product.Brand) &&
                                     string.Equals(product.Brand, trimmedQuery, StringComparison.OrdinalIgnoreCase);

                bool isBrandStartsWith = !string.IsNullOrEmpty(product.Brand) &&
                                          product.Brand.StartsWith(trimmedQuery, StringComparison.OrdinalIgnoreCase);

                bool isBrandTokenMatch = !string.IsNullOrEmpty(product.Brand) &&
                                          tokens.Any(t => product.Brand.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);

                bool isBrandMatch = isExactBrand || isBrandStartsWith || isBrandTokenMatch;

                // 1) Brand suggestion - Product.Brand is the only source of truth here.
                if (isBrandMatch)
                {
                    double score = isExactBrand ? ScoreExactBrand
                                  : isBrandStartsWith ? ScoreBrandStartsWith
                                  : ScoreBrandPartial;

                    AddOrMerge(product.Brand!, "Brand", score, product.ProductId);
                }

                // 2) Model number suggestion
                if (!string.IsNullOrEmpty(product.ModelNumber) &&
                    tokens.Any(t => product.ModelNumber.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    bool isExactModel = string.Equals(product.ModelNumber, trimmedQuery, StringComparison.OrdinalIgnoreCase);
                    double score = isExactModel ? ScoreExactModel : ScoreModelPartial;
                    AddOrMerge(product.ModelNumber, "Model", score, product.ProductId);
                }

                if (!isBrandMatch)
                    continue; // Category/specification suggestions are always brand-anchored.

                // 3) Brand + Category (Category.Name is used as-is; no translated variants invented)
                var categoryName = product.Category?.Name;
                if (!string.IsNullOrWhiteSpace(categoryName))
                {
                    AddOrMerge($"{product.Brand} {categoryName}", "Brand+Category", ScoreBrandCategory, product.ProductId);
                }

                // 4) Brand + Specification - only phrases/words that literally occur in Specs/ProductName.
                var nameField = lang.ToLower() == "ar" ? product.ProductNameAr : product.ProductNameEn;
                var specSources = new[] { product.FeatureEn, product.FeatureAr, nameField };

                foreach (var source in specSources)
                {
                    var phrases = SearchTextHelper.ExtractAdjacentSpecPhrases(source)
                        .Concat(SearchTextHelper.ExtractKnownSpecKeywords(source));

                    foreach (var phrase in phrases)
                    {
                        bool matchesQueryToken = tokens.Any(t => phrase.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);
                        double score = matchesQueryToken ? ScoreBrandSpecMatchesQuery : ScoreBrandSpec;
                        AddOrMerge($"{product.Brand} {phrase}", "Brand+Specification", score, product.ProductId);
                    }
                }
            }

            return byNormalizedText.Values
                .Select(c =>
                {
                    var popularity = c.SupportingProductIds.Sum(id => clickCounts.TryGetValue(id, out var n) ? n : 0);
                    var boost = Math.Min(popularity, MaxPopularityBoost) * 0.001; // fractional: never crosses a tier
                    return (Dto: new SearchSuggestionDto { Text = c.Text, Type = c.Type }, Rank: c.Score + boost);
                })
                // Deterministic ordering: score desc, then normalized text ascending as a stable tiebreaker.
                .OrderByDescending(x => x.Rank)
                .ThenBy(x => x.Dto.Text, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Dto)
                .Take(limit)
                .ToList();
        }

        private static string NormalizeForDedup(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;

            var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return collapsed.Trim().ToLowerInvariant();
        }
    }
}