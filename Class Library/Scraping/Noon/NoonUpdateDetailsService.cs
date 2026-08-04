using HtmlAgilityPack;
using Masloohak.Core.Entities;
using Masloohak.Infrastructure.Data;
using Masloohak.Infrastructure.Scraping.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace Masloohak.Infrastructure.Scraping.Noon
{
    /// <summary>
    /// Completes the data for Noon products that Discovery already inserted but only partially
    /// filled in (StoreProduct.IsDetailsFetched == false). Same responsibility split as Amazon:
    /// NoonDiscoveryService only discovers products; this service is what completes them. Never
    /// touches NoonDiscoveryService and never creates new Products/StoreProducts - it only updates
    /// existing rows.
    ///
    /// (STAGE 1-7 history unchanged - see prior revisions.)
    ///
    /// =====================================================================================
    /// STAGE 8 (this revision - FEATUREEN / FEATUREAR ONLY):
    ///
    ///   Product.Specs was replaced by Product.FeatureEn / Product.FeatureAr on the entity/schema
    ///   side (done outside this file). This revision updates ONLY how this service populates
    ///   those two fields - nothing else changed.
    ///
    ///   1) FeatureEn: exactly the same spec-table extraction that used to feed the old
    ///      Product.Specs (parsed.SpecLines, taken from the PRIMARY fetch - always the saudi-en
    ///      URL stored in OriginalUrl) is now merged additively into Product.FeatureEn instead.
    ///      Same dedup-by-exact-line behavior as before, just a renamed target field.
    ///
    ///   2) FeatureAr (NEW): genuine Arabic feature/spec lines, extracted the same way
    ///      ProductNameAr already was - by parsing the saudi-ar fallback page with the SAME
    ///      ParseDetailPage() method (so SpecRowsXPath/SpecNameRelativeXPath/
    ///      SpecValueRelativeXPath - already used for FeatureEn - are reused verbatim, no new
    ///      selectors). Each resulting spec line is kept only if it genuinely contains Arabic
    ///      characters (the spec label is translated on the Arabic page even when the value
    ///      itself, e.g. "white" or "97 cm", is not - confirmed from the client's own devtools
    ///      screenshots of both locales). FeatureAr is fill-only-if-not-already-genuinely-Arabic;
    ///      if nothing genuine is found this run, it is simply left as-is (it's a new column that
    ///      starts empty, so there is no legacy "clear the bad English value" case the way there
    ///      was for ProductNameAr). FeatureEn is NEVER used as a fallback source for FeatureAr.
    ///
    ///   3) SHARED ARABIC FETCH: ProductNameAr resolution and FeatureAr resolution are now both
    ///      driven by one combined helper, ResolveArabicContentAsync, so the saudi-ar fallback
    ///      page is fetched AT MOST ONCE per product per run (only when at least one of the two
    ///      fields still needs it), instead of adding a second, separate Arabic fetch. The
    ///      ProductNameAr decision rules themselves (genuine-Arabic-only, no English fallback,
    ///      invalid/English existing values are treated as not-filled and cleared if nothing
    ///      genuine is found) are IDENTICAL to STAGE 6 - only the code location moved so the
    ///      fetch can be shared.
    ///
    ///   Untouched in this revision: image extraction (ExtractMainProductImage/HasValidImage),
    ///   Brand/ModelNumber extraction, the STAGE 7 non-Split check and its early-return shape,
    ///   IsDetailsFetched semantics (image remains the only mandatory field), batching,
    ///   MaxProductsPerRun, quota handling, and Hangfire-facing shape.
    /// =====================================================================================
    /// </summary>
    public class NoonUpdateDetailsService
    {
        private readonly MasloohakDbContext _context;
        private readonly ILogger<NoonUpdateDetailsService> _logger;
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly NoonProductDetailsSettings _settings;

        private static readonly string[] CaptchaIndicators = new[]
        {
            "captcha",
            "access denied",
            "are you a human",
            "unusual traffic",
            "robot check",
            "checking your browser",
            "chlgeid"
        };

        private static class NoonDetailPageSelectors
        {
            public const string ProductTitleArabicXPath =
                "//div[contains(@class,'_coreDetailsCtr_')]//h1/span[contains(@class,'_title_')]";

            public const string ImageGalleryContainerXPath =
                "//div[contains(@class,'_imageGalleryCtr_')]";

            public const string ImageMagnifyClassFragment = "_imageMagnify_";

            public const string RealImageCdnPrefix = "https://f.nooncdn.com/p/";

            public const string BrandStoreTextXPath =
                "//a[contains(@class,'_brandStoreLink_')]//span[contains(@class,'_textContent_') and contains(@class,'_brandStoreText_')]";

            public const string SpecRowsXPath =
                "//div[contains(@class,'_tableCtr_')]//table/tbody/tr";

            public const string SpecNameRelativeXPath = ".//td[contains(@class,'_specName_')]";
            public const string SpecValueRelativeXPath = ".//td[contains(@class,'_specValue_')]";

            public static readonly HashSet<string> ModelNumberSpecLabels = new(StringComparer.OrdinalIgnoreCase)
            {
                "رقم الموديل",
                "اسم الموديل",
                "Model Number",
                "Model Name"
            };
        }

        // Everything parsed off one detail-page fetch, kept separate from the entities so
        // nothing touches Product/StoreProduct until every mandatory field has been validated.
        // Reused as-is for BOTH the primary (saudi-en) fetch and the saudi-ar fallback fetch -
        // same selectors, same shape, just called against a different HTML document.
        private class DetailPageParseResult
        {
            public string? ProductNameAr { get; set; }
            public string? ImageUrl { get; set; }
            public string? BrandText { get; set; }
            public string? ModelNumberFromSpecs { get; set; }
            public List<string> SpecLines { get; set; } = new();
        }

        public NoonUpdateDetailsService(
            MasloohakDbContext context,
            ILogger<NoonUpdateDetailsService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;
            _httpClient = httpClientFactory.CreateClient("ZenRows");
            _apiKey = configuration["ZenRows:ApiKey"] ?? throw new ArgumentNullException("ZenRows API Key is missing.");
            _settings = configuration.GetSection("NoonProductDetails").Get<NoonProductDetailsSettings>()
                        ?? new NoonProductDetailsSettings();
        }

        // ---------------------------------------------------------------------
        // Entry point. Batching/quota/MaxProductsPerRun/Hangfire-facing shape is UNCHANGED.
        // Verified: with BatchSize=5, MaxProductsPerRun=5, one execution pulls at most 5 rows
        // and stops the instant (updated+failed) reaches 5 - it never continues into a second
        // batch beyond the cap.
        // ---------------------------------------------------------------------
        public async Task UpdateProductDetailsAsync()
        {
            const int NoonStoreId = 2;

            var stopwatch = Stopwatch.StartNew();

            int totalUpdated = 0, totalFailed = 0, batchNumber = 0;
            bool quotaExceeded = false;
            bool maxProductsReached = false;

            var processedThisRun = new HashSet<int>();

            while (!quotaExceeded && !maxProductsReached)
            {
                int takeCount = _settings.BatchSize;

                if (_settings.MaxProductsPerRun > 0)
                {
                    int alreadyProcessed = totalUpdated + totalFailed;
                    int remainingCap = _settings.MaxProductsPerRun - alreadyProcessed;

                    if (remainingCap <= 0)
                    {
                        maxProductsReached = true;
                        break;
                    }

                    takeCount = Math.Min(_settings.BatchSize, remainingCap);
                }

                var batch = await _context.StoreProducts
                    .Include(sp => sp.Product)
                    .Where(sp =>
                        sp.StoreId == NoonStoreId &&
                        sp.IsActive &&
                        !sp.IsDetailsFetched &&
                        !processedThisRun.Contains(sp.StoreProductId))
                    .OrderBy(sp => sp.StoreProductId)
                    .Take(takeCount)
                    .ToListAsync();

                if (batch.Count == 0)
                    break;

                batchNumber++;
                _logger.LogInformation(
                    "NoonUpdateDetails: batch #{batchNumber} - {count} product(s).",
                    batchNumber, batch.Count);

                foreach (var storeProduct in batch)
                {
                    processedThisRun.Add(storeProduct.StoreProductId);

                    try
                    {
                        await ProcessOneAsync(storeProduct);
                        totalUpdated++;
                    }
                    catch (ZenRowsQuotaExceededException)
                    {
                        totalFailed++;
                        quotaExceeded = true;

                        _logger.LogError(
                            "NoonUpdateDetails: ZenRows quota exhausted (AUTH004) - aborting this run immediately. " +
                            "Every product not yet successfully updated will simply be retried on the next run.");

                        break;
                    }
                    catch (Exception ex)
                    {
                        totalFailed++;
                        _logger.LogWarning(ex,
                            "NoonUpdateDetails: Product {productId} | Code={code} | Skipped\nReason: {reason}",
                            storeProduct.ProductId, storeProduct.Asin, ex.Message);
                    }

                    if (quotaExceeded) break;

                    if (_settings.MaxProductsPerRun > 0 &&
                        (totalUpdated + totalFailed) >= _settings.MaxProductsPerRun)
                    {
                        maxProductsReached = true;
                        break;
                    }

                    await ZenRowsHelper.RandomDelayAsync();
                }

                if (quotaExceeded || maxProductsReached) break;

                await ZenRowsHelper.RandomDelayAsync(20_000, 40_000);
            }

            int remainingPending = await _context.StoreProducts
                .CountAsync(sp =>
                    sp.StoreId == NoonStoreId &&
                    sp.IsActive &&
                    !sp.IsDetailsFetched);

            stopwatch.Stop();
            _logger.LogInformation(
                "NoonUpdateDetails finished.\n" +
                "Products Updated: {updated}\n" +
                "Failed: {failed}\n" +
                "Remaining Pending Products: {remaining}\n" +
                "Stopped Early (Quota Exhausted): {quotaExceeded}\n" +
                "Stopped Early (MaxProductsPerRun Reached): {maxProductsReached}\n" +
                "Execution Time: {time}",
                totalUpdated, totalFailed, remainingPending, quotaExceeded, maxProductsReached,
                stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));
        }

        // ---------------------------------------------------------------------------------------

        private async Task ProcessOneAsync(StoreProduct storeProduct)
        {
            string targetUrl = storeProduct.OriginalUrl;
            if (string.IsNullOrWhiteSpace(targetUrl))
                throw new InvalidOperationException("OriginalUrl is empty.");

            var product = storeProduct.Product;
            if (product == null)
                throw new InvalidOperationException("StoreProduct has no linked Product - cannot update.");

            // Primary fetch: ALWAYS the original URL exactly as stored (saudi-en). Never
            // rewritten, never persisted differently. UNCHANGED.
            var fetchResult = await FetchProductPageWithFallbackAsync(storeProduct.ProductId, storeProduct.Asin, targetUrl);

            if (!fetchResult.Success || string.IsNullOrWhiteSpace(fetchResult.Body))
                throw new InvalidOperationException($"ZenRows fetch failed ({fetchResult.StatusCode?.ToString() ?? "no response"}).");

            string html = fetchResult.Body;

            _logger.LogInformation(
                "NoonUpdateDetails: Product {productId} | Code={code} | Mode={mode} | HTML length: {length} chars",
                storeProduct.ProductId, storeProduct.Asin, fetchResult.FinalMode, html.Length);

            string first2000 = html.Length > 2000 ? html.Substring(0, 2000) : html;
            _logger.LogDebug(
                "NoonUpdateDetails: Product {productId} | Code={code} | First 2000 chars of HTML:\n{snippet}",
                storeProduct.ProductId, storeProduct.Asin, first2000);

            var parsed = ParseDetailPage(html);

            // ---------------------------------------------------------------------------
            // STAGE 7 (UNCHANGED): non-Split air conditioner filtering. Runs before any
            // image/name/feature work. If this product is not a genuine Split AC, it is forced
            // inactive and no further detail processing happens for it this run - ImageUrl,
            // ProductNameAr, FeatureEn, FeatureAr, Brand, and ModelNumber are all left exactly
            // as they were (never cleared).
            // ---------------------------------------------------------------------------
            string? classificationTitle = !string.IsNullOrWhiteSpace(parsed.ProductNameAr)
                ? parsed.ProductNameAr
                : product.ProductNameEn;

            if (!NoonProductTypeClassifier.IsSplitAirConditioner(classificationTitle))
            {
                _logger.LogInformation(
                    "NoonUpdateDetails: Product {productId} | Code={code} | Classified as a non-Split air conditioner ('{title}') - marking inactive, skipping further detail processing.",
                    storeProduct.ProductId, storeProduct.Asin, classificationTitle ?? "(no title)");

                storeProduct.IsActive = false;
                storeProduct.IsDetailsFetched = true;
                storeProduct.LastUpdatedAt = DateTime.UtcNow;

                await _context.SaveChangesAsync();
                return;
            }

            // --- Image (UNCHANGED - STAGE 4 logic, already correct) ---
            bool currentImageValid = HasValidImage(storeProduct.ImageUrl);

            if (!currentImageValid)
            {
                _logger.LogInformation(
                    "NoonUpdateDetails: Product {productId} | Code={code} | Current image is placeholder. Trying to fetch real product image...",
                    storeProduct.ProductId, storeProduct.Asin);

                if (HasValidImage(parsed.ImageUrl))
                {
                    _logger.LogInformation(
                        "NoonUpdateDetails: Product {productId} | Code={code} | Real product image extracted successfully.",
                        storeProduct.ProductId, storeProduct.Asin);
                }
                else
                {
                    _logger.LogWarning(
                        "NoonUpdateDetails: Product {productId} | Code={code} | Real product image was not found. Keeping existing placeholder image.",
                        storeProduct.ProductId, storeProduct.Asin);
                }
            }

            // --- ProductNameAr + FeatureAr (STAGE 8: shared Arabic-locale fetch) ---
            var (resolvedNameAr, resolvedFeatureArLines) =
                await ResolveArabicContentAsync(storeProduct, targetUrl, parsed.ProductNameAr);

            // Image remains the ONLY mandatory field for completion (unchanged from STAGE 2).
            bool imageMissing = !currentImageValid && !HasValidImage(parsed.ImageUrl);

            if (imageMissing)
                throw new InvalidOperationException("Could not extract a real product image (missing entirely, or only a placeholder image was found).");

            var filledFields = new List<string>();

            // ---------------------------------------------------------------------------
            // ProductNameAr write logic (STAGE 6, UNCHANGED):
            //   - existing value already genuinely Arabic -> untouched.
            //   - existing value invalid (empty OR non-Arabic) AND a genuine Arabic value was
            //     resolved this run -> write it.
            //   - existing value invalid AND nothing genuine was found this run -> clear it to
            //     empty string. Never writes English under any path.
            // ---------------------------------------------------------------------------
            bool existingNameArValid = !string.IsNullOrWhiteSpace(product.ProductNameAr)
                                        && ContainsArabicCharacters(product.ProductNameAr);

            if (!existingNameArValid)
            {
                if (!string.IsNullOrWhiteSpace(resolvedNameAr))
                {
                    product.ProductNameAr = resolvedNameAr;
                    filledFields.Add("ProductNameAr");
                }
                else if (!string.IsNullOrEmpty(product.ProductNameAr))
                {
                    product.ProductNameAr = string.Empty;
                    filledFields.Add("ProductNameAr(cleared - was invalid/non-Arabic)");
                }
            }

            // ---------------------------------------------------------------------------
            // STAGE 8 (NEW): FeatureAr write logic - fill-only-if-not-already-genuinely-Arabic.
            // FeatureAr is a new column that starts empty for every product, so there is no
            // legacy "existing English value" case to clear the way there was for ProductNameAr -
            // if nothing genuine is found this run, FeatureAr is simply left as it was.
            // FeatureEn is never used as a source here.
            // ---------------------------------------------------------------------------
            bool existingFeatureArValid = !string.IsNullOrWhiteSpace(product.FeatureAr)
                                           && ContainsArabicCharacters(product.FeatureAr);

            if (!existingFeatureArValid && resolvedFeatureArLines.Count > 0)
            {
                product.FeatureAr = string.Join(Environment.NewLine, resolvedFeatureArLines);
                filledFields.Add("FeatureAr");
            }

            if (!currentImageValid && HasValidImage(parsed.ImageUrl))
            {
                storeProduct.ImageUrl = parsed.ImageUrl;
                filledFields.Add("ImageUrl");
            }

            // Brand: fill-only-if-empty, never overwrite what Discovery already parsed from the title. UNCHANGED.
            if (string.IsNullOrWhiteSpace(product.Brand) && !string.IsNullOrWhiteSpace(parsed.BrandText))
            {
                product.Brand = parsed.BrandText;
                filledFields.Add("Brand");
            }

            // ModelNumber: same fill-only-if-empty rule, never overwrite Discovery's value. UNCHANGED.
            if (string.IsNullOrWhiteSpace(product.ModelNumber) && !string.IsNullOrWhiteSpace(parsed.ModelNumberFromSpecs))
            {
                product.ModelNumber = parsed.ModelNumberFromSpecs;
                filledFields.Add("ModelNumber");
            }

            // ---------------------------------------------------------------------------
            // STAGE 8: FeatureEn (replaces the old Specs merge). Same extra-lines-from-the-
            // detail-page's Specifications table, additive only, de-duplicated by exact line -
            // only the target field changed from Product.Specs to Product.FeatureEn.
            // ---------------------------------------------------------------------------
            if (parsed.SpecLines.Count > 0)
            {
                var existingLines = string.IsNullOrWhiteSpace(product.FeatureEn)
                    ? new List<string>()
                    : product.FeatureEn.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).ToList();

                int before = existingLines.Count;
                foreach (var line in parsed.SpecLines)
                {
                    if (!existingLines.Contains(line, StringComparer.OrdinalIgnoreCase))
                        existingLines.Add(line);
                }

                if (existingLines.Count > before)
                {
                    product.FeatureEn = string.Join(Environment.NewLine, existingLines);
                    filledFields.Add($"FeatureEn(+{existingLines.Count - before} line(s))");
                }
            }

            storeProduct.IsDetailsFetched = true;
            storeProduct.LastUpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "NoonUpdateDetails: Product {productId} | Code={code} | Completed. Fields filled this run: {fields}",
                storeProduct.ProductId, storeProduct.Asin,
                filledFields.Count > 0 ? string.Join(", ", filledFields) : "(none - everything required was already present)");
        }

        // ---------------------------------------------------------------------------------------
        // STAGE 8: combined Arabic-locale resolver for ProductNameAr AND FeatureAr. Fetches the
        // saudi-ar fallback page AT MOST ONCE per call (only if at least one of the two fields
        // still needs resolving), and reuses the existing ParseDetailPage() method against that
        // page - no new selectors were added, SpecRowsXPath/SpecNameRelativeXPath/
        // SpecValueRelativeXPath are the exact same ones already used for FeatureEn.
        //
        // ProductNameAr decision rules are IDENTICAL to STAGE 6 (genuine-Arabic-only, no English
        // fallback of any kind). FeatureAr lines are taken from the Arabic page's spec table,
        // keeping only lines that genuinely contain Arabic characters (defensive filter, since a
        // spec label is translated even when its value sometimes is not, e.g. "white", "97 cm").
        // ---------------------------------------------------------------------------------------
        private async Task<(string? NameAr, List<string> FeatureArLines)> ResolveArabicContentAsync(
            StoreProduct storeProduct, string primaryUrl, string? primaryParsedName)
        {
            var product = storeProduct.Product;
            var featureArLines = new List<string>();

            bool existingNameArValid = !string.IsNullOrWhiteSpace(product?.ProductNameAr)
                                        && ContainsArabicCharacters(product.ProductNameAr);
            bool existingFeatureArValid = !string.IsNullOrWhiteSpace(product?.FeatureAr)
                                           && ContainsArabicCharacters(product.FeatureAr);

            string? nameArResult = null;

            // Priority 1 for the name: the primary page's own title, if genuinely Arabic.
            if (!existingNameArValid && !string.IsNullOrWhiteSpace(primaryParsedName) && ContainsArabicCharacters(primaryParsedName))
                nameArResult = primaryParsedName;

            bool stillNeedNameFromArabicPage = !existingNameArValid && nameArResult == null;
            bool stillNeedFeatureFromArabicPage = !existingFeatureArValid;

            if (!stillNeedNameFromArabicPage && !stillNeedFeatureFromArabicPage)
            {
                // Both already satisfied - no need to spend an extra fetch.
                return (nameArResult, featureArLines);
            }

            string? arabicUrl = TryBuildArabicLocaleUrl(primaryUrl);
            if (arabicUrl == null)
            {
                if (stillNeedNameFromArabicPage)
                {
                    _logger.LogWarning(
                        "NoonUpdateDetails: Product {productId} | Code={code} | No genuine Arabic product name found on the primary page, and OriginalUrl doesn't look like a saudi-en URL so no Arabic fallback fetch is possible.",
                        storeProduct.ProductId, storeProduct.Asin);
                }
                return (nameArResult, featureArLines);
            }

            var arabicFetch = await FetchProductPageWithFallbackAsync(storeProduct.ProductId, storeProduct.Asin, arabicUrl);
            if (!arabicFetch.Success || string.IsNullOrWhiteSpace(arabicFetch.Body))
            {
                _logger.LogWarning(
                    "NoonUpdateDetails: Product {productId} | Code={code} | Arabic-locale fallback fetch failed ({status}).",
                    storeProduct.ProductId, storeProduct.Asin, arabicFetch.StatusCode?.ToString() ?? "no response");
                return (nameArResult, featureArLines);
            }

            _logger.LogInformation(
                "NoonUpdateDetails: Product {productId} | Code={code} | Arabic-locale fallback used. Mode={mode}, HTML length: {length} chars.",
                storeProduct.ProductId, storeProduct.Asin, arabicFetch.FinalMode, arabicFetch.Body.Length);

            var arabicParsed = ParseDetailPage(arabicFetch.Body);

            if (stillNeedNameFromArabicPage
                && !string.IsNullOrWhiteSpace(arabicParsed.ProductNameAr)
                && ContainsArabicCharacters(arabicParsed.ProductNameAr))
            {
                nameArResult = arabicParsed.ProductNameAr;
            }
            else if (stillNeedNameFromArabicPage)
            {
                _logger.LogWarning(
                    "NoonUpdateDetails: Product {productId} | Code={code} | No genuine Arabic product name found on either locale page this run.",
                    storeProduct.ProductId, storeProduct.Asin);
            }

            if (stillNeedFeatureFromArabicPage && arabicParsed.SpecLines.Count > 0)
            {
                featureArLines = arabicParsed.SpecLines
                    .Where(line => !string.IsNullOrWhiteSpace(line) && ContainsArabicCharacters(line))
                    .ToList();

                if (featureArLines.Count == 0)
                {
                    _logger.LogWarning(
                        "NoonUpdateDetails: Product {productId} | Code={code} | Arabic-locale page had a specifications table, but none of its lines contained genuine Arabic text.",
                        storeProduct.ProductId, storeProduct.Asin);
                }
            }

            return (nameArResult, featureArLines);
        }

        private DetailPageParseResult ParseDetailPage(string html)
        {
            var result = new DetailPageParseResult();

            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var titleNode = doc.DocumentNode.SelectSingleNode(NoonDetailPageSelectors.ProductTitleArabicXPath);
            if (titleNode != null)
                result.ProductNameAr = HtmlEntity.DeEntitize(titleNode.InnerText)?.Trim();

            result.ImageUrl = ExtractMainProductImage(doc);

            var brandNode = doc.DocumentNode.SelectSingleNode(NoonDetailPageSelectors.BrandStoreTextXPath);
            if (brandNode != null)
            {
                var brandText = HtmlEntity.DeEntitize(brandNode.InnerText)?.Trim();
                if (!string.IsNullOrWhiteSpace(brandText))
                    result.BrandText = brandText;
            }

            var rows = doc.DocumentNode.SelectNodes(NoonDetailPageSelectors.SpecRowsXPath);
            if (rows != null)
            {
                foreach (var row in rows)
                {
                    var nameNode = row.SelectSingleNode(NoonDetailPageSelectors.SpecNameRelativeXPath);
                    var valueNode = row.SelectSingleNode(NoonDetailPageSelectors.SpecValueRelativeXPath);
                    if (nameNode == null || valueNode == null) continue;

                    string? specName = HtmlEntity.DeEntitize(nameNode.InnerText)?.Trim();
                    string? specValue = HtmlEntity.DeEntitize(valueNode.InnerText)?.Trim();
                    if (string.IsNullOrWhiteSpace(specName) || string.IsNullOrWhiteSpace(specValue)) continue;

                    result.SpecLines.Add($"{specName}: {specValue}");

                    if (result.ModelNumberFromSpecs == null
                        && NoonDetailPageSelectors.ModelNumberSpecLabels.Contains(specName))
                    {
                        result.ModelNumberFromSpecs = specValue;
                    }
                }
            }

            return result;
        }

        private static string? ExtractMainProductImage(HtmlDocument doc)
        {
            var galleryContainer = doc.DocumentNode.SelectSingleNode(NoonDetailPageSelectors.ImageGalleryContainerXPath);
            if (galleryContainer == null)
                return null;

            var imgNodes = galleryContainer.SelectNodes(".//img");
            if (imgNodes == null || imgNodes.Count == 0)
                return null;

            var magnifyImg = imgNodes.FirstOrDefault(n =>
                (n.GetAttributeValue("class", "") ?? string.Empty)
                    .IndexOf(NoonDetailPageSelectors.ImageMagnifyClassFragment, StringComparison.OrdinalIgnoreCase) >= 0);

            string? magnifySrc = magnifyImg?.GetAttributeValue("src", null);
            if (IsRealProductImage(magnifySrc))
                return magnifySrc;

            foreach (var img in imgNodes)
            {
                if (ReferenceEquals(img, magnifyImg))
                    continue;

                string? src = img.GetAttributeValue("src", null);
                if (IsRealProductImage(src) &&
                    src!.StartsWith(NoonDetailPageSelectors.RealImageCdnPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return src;
                }
            }

            return null;
        }

        private static bool IsRealProductImage(string? src)
        {
            if (string.IsNullOrWhiteSpace(src)) return false;
            if (!src.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return false;
            if (src.IndexOf("placeholder", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        private static bool HasValidImage(string? imageUrl)
        {
            if (string.IsNullOrWhiteSpace(imageUrl))
                return false;

            if (imageUrl.Contains("media-placeholder.svg", StringComparison.OrdinalIgnoreCase))
                return false;

            if (imageUrl.Contains("placeholder", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        private static bool ContainsArabicCharacters(string text) =>
            text.Any(c => c >= '\u0600' && c <= '\u06FF');

        private static string? TryBuildArabicLocaleUrl(string url)
        {
            if (url.Contains("/saudi-en/", StringComparison.OrdinalIgnoreCase))
                return url.Replace("/saudi-en/", "/saudi-ar/", StringComparison.OrdinalIgnoreCase);

            return null;
        }

        private async Task<ProductFetchResult> FetchProductPageWithFallbackAsync(int productId, string code, string url)
        {
            string basicUrl = ZenRowsHelper.BuildUrl(_apiKey, url, autoparse: false, premiumProxy: false);

            var basicResult = await GetWithRetryAsync(basicUrl);
            if (!LooksBlocked(basicResult, out string basicReason))
            {
                return new ProductFetchResult
                {
                    Success = basicResult.Success,
                    Body = basicResult.Body,
                    StatusCode = basicResult.StatusCode,
                    FinalMode = "Basic"
                };
            }

            _logger.LogWarning(
                "NoonUpdateDetails: Product {productId} | Code={code} | Basic fetch looked blocked ({reason}). Escalating to Protected.",
                productId, code, basicReason);

            string protectedUrl = ZenRowsHelper.BuildUrl(_apiKey, url, autoparse: false, premiumProxy: true);
            var protectedResult = await GetWithRetryAsync(protectedUrl);

            return new ProductFetchResult
            {
                Success = protectedResult.Success,
                Body = protectedResult.Body,
                StatusCode = protectedResult.StatusCode,
                FinalMode = "Protected"
            };
        }

        private async Task<RawZenRowsResult> GetWithRetryAsync(string url)
        {
            var (success, body, statusCode, _) = await ZenRowsHelper.GetWithRetryAsync(_httpClient, url, _logger);
            return new RawZenRowsResult { Success = success, Body = body, StatusCode = statusCode };
        }

        private bool LooksBlocked(RawZenRowsResult result, out string reason)
        {
            if (!result.Success)
            {
                reason = $"HTTP request failed (status: {result.StatusCode?.ToString() ?? "none"}).";
                return true;
            }

            if (string.IsNullOrEmpty(result.Body))
            {
                reason = "Response body was empty.";
                return true;
            }

            if (result.Body.Length < 10000)
            {
                reason = $"Response body suspiciously short ({result.Body.Length} chars) - likely a bot-check/challenge page rather than the real product page.";
                return true;
            }

            string lowerBody = result.Body.Length > 5000 ? result.Body.Substring(0, 5000).ToLowerInvariant() : result.Body.ToLowerInvariant();
            foreach (var indicator in CaptchaIndicators)
            {
                if (lowerBody.Contains(indicator))
                {
                    reason = "CAPTCHA / block page detected.";
                    return true;
                }
            }

            reason = "";
            return false;
        }

        private class RawZenRowsResult
        {
            public bool Success { get; set; }
            public string? Body { get; set; }
            public HttpStatusCode? StatusCode { get; set; }
        }

        private class ProductFetchResult
        {
            public bool Success { get; set; }
            public string? Body { get; set; }
            public HttpStatusCode? StatusCode { get; set; }
            public string FinalMode { get; set; } = "Basic";
        }
    }
}