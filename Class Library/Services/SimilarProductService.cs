using Masloohak.Core.DTOs.Products;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;
using Masloohak.Infrastructure.Utils;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Masloohak.Infrastructure.Services
{
    public class SimilarProductService : ISimilarProductService
    {
        private readonly MasloohakDbContext _context;

        // NEW: used for batch IsFavourite lookup (PART 1/5) - not involved in scoring.
        private readonly IUserFavoriteRepository _favoriteRepository;

        public SimilarProductService(MasloohakDbContext context, IUserFavoriteRepository favoriteRepository)
        {
            _context = context;
            _favoriteRepository = favoriteRepository;
        }

        // ================================================================
        // SCORING FORMULA (approved) - Max total = 28.0  -- UNCHANGED, see PART 8 requirement not to
        // modify existing SimilarProductService scoring logic.
        //   BrandScore            : 0 or 12.0            (exact Brand match)
        //   NumericSpecScore      : 0 - 8.0 (Tier 1 capacity: BTU/Ton)
        //                           0 - 3.0 (Tier 2 electrical fallback: V/Hz/W/kW/A,
        //                                    ONLY used when no Tier 1 unit is shared)
        //   MeaningfulTokenScore  : 0 - 6.0 HARD CAP (rarity-weighted name/specs tokens,
        //                                    excluding unit words and numeric-spec values)
        //   ModelNumberScore      : 0, 1.0 (partial/contains) or 2.0 (exact)
        // ================================================================
        private const double BrandScoreWeight = 12.0;
        private const double NumericSpecTier1Max = 8.0;
        private const double NumericSpecTier2Max = 3.0;
        private const double MeaningfulTokenCap = 6.0;
        private const double ModelNumberExactScore = 2.0;
        private const double ModelNumberPartialScore = 1.0;

        private static readonly string[] Tier1CapacityUnits = { "BTU", "TON" };
        private static readonly string[] Tier2ElectricalUnits = { "V", "HZ", "W", "KW", "A" };

        private static readonly Regex CapacitySpecRegex = new Regex(
            @"(?<!\w)(?<num>\d+(?:,\d{3})*(?:\.\d+)?)(?<kilo>[kK])?\s*(?<unit>BTU|Ton)(?!\w)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ElectricalSpecRegex = new Regex(
            @"(?<!\w)(?<num>\d+(?:,\d{3})*(?:\.\d+)?)\s*(?<unit>kW|Hz|W|V|A)(?!\w)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<string> UnitWordsToExclude = new(StringComparer.OrdinalIgnoreCase)
        {
            "BTU", "Ton", "V", "Hz", "W", "kW", "A", "K"
        };

        public async Task<IEnumerable<SimilarProductResponseDto>> GetSimilarProductsAsync(int productId, string lang = "en", int limit = 10, string? currentUserId = null)
        {
            // 1. Fetch the target product to compare against
            var targetProduct = await _context.Products
                .AsNoTracking()
                .Include(p => p.StoreProducts)
                .FirstOrDefaultAsync(p => p.ProductId == productId);

            if (targetProduct == null)
                return Enumerable.Empty<SimilarProductResponseDto>();

            // 2. Fetch candidates from SQL: Same Category, excluding the target product.
            // CHANGED (PART 2/3): added the availability filter at the IQueryable/SQL level -
            // p.StoreProducts.Any(sp => sp.IsActive && sp.CurrentPrice > 0) - so unavailable products
            // are excluded before they are ever loaded, scored, or ranked, instead of relying solely
            // on the in-memory `activeStoreProducts.Any()` check further below.
            var candidates = await _context.Products
                .AsNoTracking()
                .Where(p => p.CategoryId == targetProduct.CategoryId
                            && p.ProductId != productId
                            && p.StoreProducts.Any(sp => sp.IsActive && sp.CurrentPrice > 0))
                .Include(p => p.StoreProducts)
                .ToListAsync();

            if (!candidates.Any())
                return Enumerable.Empty<SimilarProductResponseDto>();

            bool isAr = lang.ToLower() == "ar";

            var targetNameTokens = FilterMeaningfulTokens(
                SearchTextHelper.TokenizeToSet(isAr ? targetProduct.ProductNameAr : targetProduct.ProductNameEn));
            // Feature text is bilingual now (FeatureEn/FeatureAr) - select the same language used for
            // the name tokens above so the comparison stays a fair, same-language match.
            var targetSpecsTokens = FilterMeaningfulTokens(
                SearchTextHelper.TokenizeToSet(isAr ? targetProduct.FeatureAr : targetProduct.FeatureEn));
            // Numeric-spec extraction previously combined BOTH name fields with the single
            // language-agnostic Specs blob (units like BTU/Ton/V are Latin-script regardless of
            // document language). To preserve that "gather every numeric token available" intent
            // now that features are split by language, both FeatureEn and FeatureAr are passed in.
            var targetNumericSpecs = ExtractNumericSpecs(
                targetProduct.ProductNameEn, targetProduct.ProductNameAr,
                targetProduct.FeatureEn, targetProduct.FeatureAr);

            // 3. First pass: apply the "must have active store listings" filter (kept as a defensive
            // no-op safety net now that candidates are already SQL-filtered above) and pre-compute
            // each surviving candidate's token sets / numeric specs once.
            var scorable = new List<(Product Product, List<StoreProduct> ActiveStoreProducts,
                HashSet<string> NameTokens, HashSet<string> SpecsTokens,
                Dictionary<string, double> NumericSpecs)>();

            foreach (var candidate in candidates)
            {
                var activeStoreProducts = candidate.StoreProducts.Where(sp => sp.IsActive && sp.CurrentPrice > 0).ToList();
                if (!activeStoreProducts.Any())
                    continue;

                var nameTokens = FilterMeaningfulTokens(
                    SearchTextHelper.TokenizeToSet(isAr ? candidate.ProductNameAr : candidate.ProductNameEn));
                var specsTokens = FilterMeaningfulTokens(
                    SearchTextHelper.TokenizeToSet(isAr ? candidate.FeatureAr : candidate.FeatureEn));
                var numericSpecs = ExtractNumericSpecs(
                    candidate.ProductNameEn, candidate.ProductNameAr,
                    candidate.FeatureEn, candidate.FeatureAr);

                scorable.Add((candidate, activeStoreProducts, nameTokens, specsTokens, numericSpecs));
            }

            if (!scorable.Any())
                return Enumerable.Empty<SimilarProductResponseDto>();

            // 4. Request-level rarity (document frequency) weighting - UNCHANGED.
            int totalCandidateCount = scorable.Count;
            var documentFrequency = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in scorable)
            {
                var combined = new HashSet<string>(item.NameTokens, StringComparer.OrdinalIgnoreCase);
                combined.UnionWith(item.SpecsTokens);

                foreach (var token in combined)
                {
                    documentFrequency[token] = documentFrequency.TryGetValue(token, out var count) ? count + 1 : 1;
                }
            }

            double TokenWeight(string token)
            {
                var df = documentFrequency.TryGetValue(token, out var count) ? count : 0;
                var weight = 1.0 - ((double)df / totalCandidateCount);
                return weight < 0 ? 0 : weight;
            }

            // 5. Second pass: compute the final weighted score per candidate. UNCHANGED.
            var scoredProducts = new List<(Product Product, double Score, List<StoreProduct> ActiveStoreProducts)>();

            foreach (var item in scorable)
            {
                double score = 0.0;

                if (!string.IsNullOrEmpty(targetProduct.Brand) &&
                    !string.IsNullOrEmpty(item.Product.Brand) &&
                    targetProduct.Brand.Equals(item.Product.Brand, StringComparison.OrdinalIgnoreCase))
                {
                    score += BrandScoreWeight;
                }

                score += ComputeNumericSpecScore(targetNumericSpecs, item.NumericSpecs);

                double rawTokenSum = 0.0;

                foreach (var token in targetNameTokens.Intersect(item.NameTokens, StringComparer.OrdinalIgnoreCase))
                    rawTokenSum += TokenWeight(token) * 1.0;

                foreach (var token in targetSpecsTokens.Intersect(item.SpecsTokens, StringComparer.OrdinalIgnoreCase))
                    rawTokenSum += TokenWeight(token) * 1.5;

                score += Math.Min(rawTokenSum, MeaningfulTokenCap);

                if (!string.IsNullOrEmpty(targetProduct.ModelNumber) && !string.IsNullOrEmpty(item.Product.ModelNumber))
                {
                    if (targetProduct.ModelNumber.Equals(item.Product.ModelNumber, StringComparison.OrdinalIgnoreCase))
                    {
                        score += ModelNumberExactScore;
                    }
                    else if (item.Product.ModelNumber.Contains(targetProduct.ModelNumber, StringComparison.OrdinalIgnoreCase) ||
                             targetProduct.ModelNumber.Contains(item.Product.ModelNumber, StringComparison.OrdinalIgnoreCase))
                    {
                        score += ModelNumberPartialScore;
                    }
                }

                scoredProducts.Add((item.Product, score, item.ActiveStoreProducts));
            }

            // 6. Sort by SimilarityScore descending, deterministic ProductId tiebreaker, then Take(limit).
            var topSimilar = scoredProducts
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Product.ProductId)
                .Take(limit)
                .ToList();

            // NEW: single batch query for IsFavourite across just the final (already-limited) result
            // set, not one call per candidate and not for the whole category.
            var favoritedProductIds = await _favoriteRepository.GetFavoritedProductIdsAsync(
                currentUserId, topSimilar.Select(x => x.Product.ProductId));

            // 7. Map to Response DTO.
            var result = topSimilar.Select(item =>
            {
                var p = item.Product;
                var activeStoreProducts = item.ActiveStoreProducts;

                var lowestStoreProduct = activeStoreProducts.OrderBy(sp => sp.CurrentPrice).FirstOrDefault();
                decimal lowestPrice = lowestStoreProduct?.CurrentPrice ?? 0;
                int storeCount = activeStoreProducts.Select(sp => sp.StoreId).Distinct().Count();
                string? imageUrl = lowestStoreProduct?.ImageUrl;

                string recommendationStatus = "Good Deal";
                if (activeStoreProducts.Count > 1)
                {
                    var avgPrice = activeStoreProducts.Average(sp => sp.CurrentPrice);
                    if (lowestPrice <= avgPrice * 0.9m)
                        recommendationStatus = "Best Price";
                    else if (lowestPrice >= avgPrice * 1.15m)
                        recommendationStatus = "Price High";
                }
                else if (activeStoreProducts.Count == 1)
                {
                    recommendationStatus = "Best Price";
                }

                return new SimilarProductResponseDto
                {
                    ProductId = p.ProductId,
                    ProductName = isAr ? p.ProductNameAr : p.ProductNameEn,
                    Brand = p.Brand,
                    ImageUrl = imageUrl,
                    LowestPrice = lowestPrice,
                    AvailableStoresCount = storeCount,
                    RecommendationStatus = recommendationStatus,
                    SimilarityScore = Math.Round(item.Score, 2),
                    // NEW
                    IsFavourite = favoritedProductIds.Contains(p.ProductId)
                };
            }).ToList();

            return result;
        }

        // ================================================================
        // Numeric specification extraction & scoring - UNCHANGED below this point.
        // ================================================================
        private static Dictionary<string, double> ExtractNumericSpecs(params string?[] textParts)
        {
            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var combinedText = string.Join(" ", textParts.Where(t => !string.IsNullOrWhiteSpace(t)));

            if (string.IsNullOrWhiteSpace(combinedText))
                return result;

            foreach (Match match in CapacitySpecRegex.Matches(combinedText))
            {
                var unit = NormalizeUnit(match.Groups["unit"].Value);
                if (result.ContainsKey(unit))
                    continue;

                if (!TryParseNumber(match.Groups["num"].Value, out var value))
                    continue;

                if (match.Groups["kilo"].Success)
                    value *= 1000.0;

                result[unit] = value;
            }

            foreach (Match match in ElectricalSpecRegex.Matches(combinedText))
            {
                var unit = NormalizeUnit(match.Groups["unit"].Value);
                if (result.ContainsKey(unit))
                    continue;

                if (!TryParseNumber(match.Groups["num"].Value, out var value))
                    continue;

                result[unit] = value;
            }

            return result;
        }

        private static string NormalizeUnit(string rawUnit)
        {
            return rawUnit.ToUpperInvariant();
        }

        private static bool TryParseNumber(string raw, out double value)
        {
            var cleaned = raw.Replace(",", "");
            return double.TryParse(
                cleaned,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out value);
        }

        private static double ComputeNumericSpecScore(Dictionary<string, double> targetSpecs, Dictionary<string, double> candidateSpecs)
        {
            double? bestTier1 = null;
            foreach (var unit in Tier1CapacityUnits)
            {
                if (targetSpecs.TryGetValue(unit, out var targetValue) &&
                    candidateSpecs.TryGetValue(unit, out var candidateValue) &&
                    targetValue > 0)
                {
                    var similarity = UnitSimilarity(targetValue, candidateValue);
                    if (bestTier1 == null || similarity > bestTier1.Value)
                        bestTier1 = similarity;
                }
            }

            if (bestTier1.HasValue)
                return bestTier1.Value * NumericSpecTier1Max;

            double? bestTier2 = null;
            foreach (var unit in Tier2ElectricalUnits)
            {
                if (targetSpecs.TryGetValue(unit, out var targetValue) &&
                    candidateSpecs.TryGetValue(unit, out var candidateValue) &&
                    targetValue > 0)
                {
                    var similarity = UnitSimilarity(targetValue, candidateValue);
                    if (bestTier2 == null || similarity > bestTier2.Value)
                        bestTier2 = similarity;
                }
            }

            return bestTier2.HasValue ? bestTier2.Value * NumericSpecTier2Max : 0.0;
        }

        private static double UnitSimilarity(double targetValue, double candidateValue)
        {
            if (targetValue <= 0)
                return 0.0;

            var similarity = 1.0 - (Math.Abs(targetValue - candidateValue) / targetValue);
            return similarity < 0 ? 0.0 : similarity;
        }

        private static HashSet<string> FilterMeaningfulTokens(HashSet<string> tokens)
        {
            var filtered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var token in tokens)
            {
                if (UnitWordsToExclude.Contains(token))
                    continue;

                if (token.All(char.IsDigit))
                    continue;

                filtered.Add(token);
            }

            return filtered;
        }
    }
}