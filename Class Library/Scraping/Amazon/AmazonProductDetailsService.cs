using HtmlAgilityPack;
using Class_Library.Scraping.Amazon;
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
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Masloohak.Infrastructure.Scraping.Amazon
{
    // Bound from the "AmazonProductDetails" section of appsettings.json (add it if missing).
    public class AmazonProductDetailsSettings
    {
        public int BatchSize { get; set; } = 20;

        // TEMPORARY (test limit): the maximum number of products a SINGLE execution of
        // UpdateProductDetailsAsync will attempt, regardless of how many StoreProducts currently
        // have IsDetailsFetched == false. Both successes and failures count toward this cap - an
        // execution stops the moment the cap is reached, not just when it runs out of pending rows.
        // The next scheduled Hangfire execution picks up where this one left off.
        // Bound from "AmazonProductDetails:MaxProductsPerRun"; defaults to 5 for testing.
        public int MaxProductsPerRun { get; set; } = 5;
    }

    /// <summary>
    /// Completes the data for products that Discovery already inserted but only partially filled in
    /// (IsDetailsFetched == false). Never touches Discovery or UpdatePrice, and never creates new
    /// Products/StoreProducts — it only updates existing rows.
    ///
    /// Fetches the product page itself with autoparse=false (raw HTML), then parses it with
    /// HtmlAgilityPack only (no regex against the HTML markup).
    /// </summary>
    public class AmazonProductDetailsService
    {
        private readonly MasloohakDbContext _context;
        private readonly ILogger<AmazonProductDetailsService> _logger;
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly AmazonProductDetailsSettings _settings;

        // --- ZenRows quota-exhaustion cooldown (shared across runs of this service) ---
        private static readonly TimeSpan QuotaCooldown = TimeSpan.FromMinutes(30);
        private static readonly object _quotaStateLock = new object();
        private static DateTime? _lastQuotaExceededAt;

        // Keys (English + Arabic, as seen on amazon.sa) that identify the "model number" row in the
        // specs/detail-bullets table. Checked in this order, case-insensitive, exact match on the key.
        private static readonly string[] ModelKeyCandidates =
        {
            "model number", "item model number", "manufacturer part number", "part number", "model",
            "رقم موديل السلعة", "رقم الموديل", "الموديل", "رقم القطعة"
        };

        // Priority 2 dedicated selector(s) for model number — mirrors the tr.po-brand pattern used
        // for Brand. Add any additional selector to this array (do not remove existing ones).
        private static readonly string[] ModelNumberXPaths =
        {
            "//tr[contains(@class,'po-model_name')]//span[contains(@class,'po-break-word')]",
            "//tr[contains(@class,'po-model_number')]//span[contains(@class,'po-break-word')]",
        };

        // Tokens like "220V", "50Hz", "18000BTU", "WiFi6" that must NEVER be treated as a model number,
        // even though they mix letters and digits.
        private static readonly Regex UnitLikeToken = new Regex(
            @"^\d+(\.\d+)?\s*(V|A|W|KW|HZ|BTU|KG|G|CM|MM|L|ML|WIFI)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Candidate tokens pulled from the English title for the model-number fallback step.
        // (Text tokenizing, not HTML parsing — HtmlAgilityPack is still what reads the DOM.)
        private static readonly Regex AlnumToken = new Regex(@"[A-Za-z0-9\-]{2,}", RegexOptions.Compiled);

        // Detects whether a string contains at least one Arabic-script character. Covers the main
        // Arabic block plus Arabic Supplement, Arabic Extended-A, and the Arabic Presentation Forms
        // blocks (some fonts/sources encode Arabic text using these). Text only — this never
        // touches HTML structure/selectors. Used both to VALIDATE genuine Arabic values (Name/
        // FeatureAr) and to REJECT Arabic values where English is required (Brand).
        private static readonly Regex ArabicCharsRegex = new Regex(
            @"[\u0600-\u06FF\u0750-\u077F\u08A0-\u08FF\uFB50-\uFDFF\uFE70-\uFEFF]",
            RegexOptions.Compiled);

        private static bool ContainsArabicText(string? text) =>
            !string.IsNullOrEmpty(text) && ArabicCharsRegex.IsMatch(text);

        // Ensures Arabic (and other non-ASCII) characters in serialized FeatureAr/FeatureEn are
        // stored as literal UTF-8 text rather than escaped \uXXXX sequences.
        private static readonly JsonSerializerOptions FeatureJsonOptions = new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
        };

        public AmazonProductDetailsService(
            MasloohakDbContext context,
            ILogger<AmazonProductDetailsService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;
            _httpClient = httpClientFactory.CreateClient("ZenRows"); // same named client Discovery uses
            _apiKey = configuration["ZenRows:ApiKey"] ?? throw new ArgumentNullException("ZenRows API Key is missing.");
            _settings = configuration.GetSection("AmazonProductDetails").Get<AmazonProductDetailsSettings>()
                        ?? new AmazonProductDetailsSettings();
        }

        // ---------------------------------------------------------------------
        // Entry point — this is the ONLY thing AmazonUpdateDetailsJob calls.
        // UNCHANGED in this update: still hard-capped at MaxProductsPerRun (default 5) attempted
        // products (success + failure) per execution.
        // ---------------------------------------------------------------------
        public async Task UpdateProductDetailsAsync()
        {
            var stopwatch = Stopwatch.StartNew();

            if (TryGetQuotaCooldownRemaining(out var cooldownRemaining))
            {
                _logger.LogWarning(
                    "AmazonProductDetails: skipping this run entirely - ZenRows quota was exhausted recently and is " +
                    "still within its {cooldownMinutes}-minute cooldown ({remainingMinutes:0} minute(s) remaining). " +
                    "No DB query or ZenRows requests will be made this run.",
                    QuotaCooldown.TotalMinutes, cooldownRemaining.TotalMinutes);
                return;
            }

            int totalCompleted = 0, totalSkipped = 0, batchNumber = 0;
            bool quotaExceeded = false;
            bool capReached = false;

            while (!quotaExceeded && !capReached)
            {
                int totalAttempted = totalCompleted + totalSkipped;
                int remainingCap = _settings.MaxProductsPerRun - totalAttempted;

                if (remainingCap <= 0)
                {
                    capReached = true;
                    break;
                }

                int takeCount = Math.Min(_settings.BatchSize, remainingCap);

                var batch = await _context.StoreProducts
                    .Include(sp => sp.Product)
                    .Where(sp => !sp.IsDetailsFetched)
                    .OrderBy(sp => sp.StoreProductId)
                    .Take(takeCount)
                    .ToListAsync();

                if (batch.Count == 0)
                    break;

                batchNumber++;
                _logger.LogInformation("AmazonProductDetails: batch #{batchNumber} — {count} product(s) (MaxProductsPerRun={cap}, attempted so far={attempted}).",
                    batchNumber, batch.Count, _settings.MaxProductsPerRun, totalAttempted);

                foreach (var storeProduct in batch)
                {
                    try
                    {
                        await ProcessOneAsync(storeProduct);
                        totalCompleted++;
                    }
                    catch (ZenRowsQuotaExceededException)
                    {
                        RecordQuotaExceeded();
                        totalSkipped++;
                        quotaExceeded = true;

                        _logger.LogError(
                            "AmazonProductDetails: ZenRows quota exhausted (AUTH004) - aborting immediately. " +
                            "This product and all remaining pending products are left retryable " +
                            "(IsDetailsFetched untouched). No further ZenRows requests will be made for {cooldownMinutes} minutes.",
                            QuotaCooldown.TotalMinutes);

                        break;
                    }
                    catch (Exception ex)
                    {
                        totalSkipped++;
                        _logger.LogWarning(ex,
                            "Product {productId} | ASIN={asin} | Skipped\nReason: {reason}",
                            storeProduct.ProductId, storeProduct.Asin, ex.Message);
                    }

                    if (quotaExceeded) break;

                    if (totalCompleted + totalSkipped >= _settings.MaxProductsPerRun)
                    {
                        capReached = true;
                        _logger.LogInformation(
                            "AmazonProductDetails: reached MaxProductsPerRun={cap} for this execution — stopping. " +
                            "Remaining pending products (if any) will be picked up by the next scheduled execution.",
                            _settings.MaxProductsPerRun);
                        break;
                    }

                    await ZenRowsHelper.RandomDelayAsync();
                }

                if (quotaExceeded || capReached) break;

                await ZenRowsHelper.RandomDelayAsync(20_000, 40_000);
            }

            int remainingPending = await _context.StoreProducts.CountAsync(sp => !sp.IsDetailsFetched);

            stopwatch.Stop();
            _logger.LogInformation(
                "AmazonProductDetails finished.\n" +
                "Total Products Updated: {completed}\n" +
                "Skipped: {skipped}\n" +
                "Remaining Pending Products: {remaining}\n" +
                "Stopped Early (Quota Exhausted): {quotaExceeded}\n" +
                "Stopped Early (MaxProductsPerRun Reached): {capReached}\n" +
                "MaxProductsPerRun: {cap}\n" +
                "Execution Time: {time}",
                totalCompleted, totalSkipped, remainingPending, quotaExceeded, capReached,
                _settings.MaxProductsPerRun, stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));
        }

        private static bool TryGetQuotaCooldownRemaining(out TimeSpan remaining)
        {
            lock (_quotaStateLock)
            {
                if (_lastQuotaExceededAt.HasValue)
                {
                    var elapsed = DateTime.UtcNow - _lastQuotaExceededAt.Value;
                    if (elapsed < QuotaCooldown)
                    {
                        remaining = QuotaCooldown - elapsed;
                        return true;
                    }
                }
            }

            remaining = TimeSpan.Zero;
            return false;
        }

        private static void RecordQuotaExceeded()
        {
            lock (_quotaStateLock)
            {
                _lastQuotaExceededAt = DateTime.UtcNow;
            }
        }

        private async Task ProcessOneAsync(StoreProduct storeProduct)
        {
            var product = storeProduct.Product;
            if (product == null)
                throw new InvalidOperationException($"StoreProduct {storeProduct.StoreProductId} has no linked Product.");

            string targetUrl = storeProduct.OriginalUrl;
            if (string.IsNullOrWhiteSpace(targetUrl))
                throw new InvalidOperationException("OriginalUrl is empty.");

            // NON-SPLIT GUARD: re-check BOTH the stored English and Arabic names before spending a
            // ZenRows request, using the language-aware classifier overload. Either field
            // independently showing clear non-Split evidence is enough to block processing. On a
            // match: mark inactive, mark details as "fetched" (never retried), skip the fetch
            // entirely, and never modify any existing stored field.
            if (AmazonProductTypeClassifier.IsDefinitelyNonSplitAc(product.ProductNameEn, product.ProductNameAr))
            {
                storeProduct.IsActive = false;
                storeProduct.IsDetailsFetched = true;
                storeProduct.LastUpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();

                _logger.LogInformation(
                    "Product {productId} | ASIN={asin} | Classified as non-Split AC (EN='{titleEn}', AR='{titleAr}') during details " +
                    "processing - IsActive set to false, detail extraction skipped, no existing fields modified.",
                    product.ProductId, storeProduct.Asin, product.ProductNameEn, product.ProductNameAr);

                return;
            }

            const string ProxyCountry = "sa";
            const bool AutoParse = false;
            const bool PremiumProxy = true;

            long sessionId = Random.Shared.NextInt64(1, 99_999);

            string requestUrl = StripForcedEnglishLocale(targetUrl);

            _logger.LogInformation(
                "Product {productId} | ASIN={asin} | Outgoing ZenRows Request:\n" +
                "OriginalUrl: {original}\n" +
                "NormalizedUrl: {normalized}\n" +
                "proxy_country: {country}\n" +
                "premium_proxy: {premium}\n" +
                "autoparse: {autoparse}\n" +
                "session_id: {sessionId}",
                product.ProductId, storeProduct.Asin,
                targetUrl, requestUrl, ProxyCountry, PremiumProxy, AutoParse, sessionId);

            string zenRowsUrl = ZenRowsHelper.BuildUrl(_apiKey, requestUrl, autoparse: AutoParse, premiumProxy: PremiumProxy,
                proxyCountry: ProxyCountry, sessionId: sessionId);
            _logger.LogInformation("Product {productId} | ASIN={asin} | Final ZenRows URL: {url}",
                product.ProductId, storeProduct.Asin, zenRowsUrl);

            var (success, html, statusCode, contentType) = await ZenRowsHelper.GetWithRetryAsync(_httpClient, zenRowsUrl, _logger);

            string responseType = !string.IsNullOrEmpty(contentType)
                ? contentType
                : "(unknown — no Content-Type on response)";

            if (!success || string.IsNullOrWhiteSpace(html))
            {
                _logger.LogWarning(
                    "Product {productId} | ASIN={asin} | Final Diagnosis:\n" +
                    "ZenRows Request:\n" +
                    "Success: {success}\n" +
                    "Status Code: {status}\n" +
                    "Response Type: {responseType}\n" +
                    "HTML Language: (n/a — fetch failed)\n" +
                    "Contains Arabic: (n/a)\n" +
                    "Arabic Name Found: false\n" +
                    "Brand Found: false\n" +
                    "Model Found: false\n" +
                    "Image Found: false\n" +
                    "FeatureEn Found: false\n" +
                    "FeatureAr Found: false",
                    product.ProductId, storeProduct.Asin,
                    success, statusCode?.ToString() ?? "(none)", responseType);

                throw new InvalidOperationException($"ZenRows fetch failed ({statusCode?.ToString() ?? "no response"}).");
            }

            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var rawTitleNode = doc.DocumentNode.SelectSingleNode("//*[@id='productTitle']");
            _logger.LogInformation("Product {productId} | ASIN={asin} | Raw productTitle HTML:\n{html}",
                product.ProductId, storeProduct.Asin, rawTitleNode?.OuterHtml ?? "(node not found)");

            string? pageTitle = doc.DocumentNode.SelectSingleNode("//title")?.InnerText?.Trim();
            _logger.LogInformation("Product {productId} | ASIN={asin} | <title>: {title}",
                product.ProductId, storeProduct.Asin, pageTitle ?? "(none)");

            string? htmlLang = doc.DocumentNode.SelectSingleNode("//html")?.GetAttributeValue("lang", null);
            _logger.LogInformation("Product {productId} | ASIN={asin} | <html lang=\"{lang}\">",
                product.ProductId, storeProduct.Asin, htmlLang ?? "(none)");

            _logger.LogInformation("Product {productId} | ASIN={asin} | HTML length: {length} chars",
                product.ProductId, storeProduct.Asin, html.Length);

            string first1000 = html.Length > 1000 ? html.Substring(0, 1000) : html;
            _logger.LogInformation("Product {productId} | ASIN={asin} | First 1000 chars of HTML:\n{snippet}",
                product.ProductId, storeProduct.Asin, first1000);

            bool pageLooksEnglish = htmlLang != null && htmlLang.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            if (pageLooksEnglish)
            {
                _logger.LogWarning(
                    "Product {productId} | ASIN={asin} | ZenRows still returned an ENGLISH page (html lang=\"{lang}\") " +
                    "even with proxy_country=sa. Original URL was: {original} | Requested URL was: {requested}",
                    product.ProductId, storeProduct.Asin, htmlLang, targetUrl, requestUrl);
            }

            bool gotArabicName = false, gotBrand = false, gotModel = false, gotImage = false, gotFeatureEn = false, gotFeatureAr = false;

            // 1) Arabic name ---------------------------------------------------
            string? arabicName = ParseProductNameAr(doc);
            _logger.LogInformation("Product {productId} | ASIN={asin} | Extracted title: {title}",
                product.ProductId, storeProduct.Asin, arabicName ?? "(null)");

            bool containsArabic = ContainsArabicText(arabicName);
            _logger.LogInformation("Product {productId} | ASIN={asin} | ContainsArabic={containsArabic}",
                product.ProductId, storeProduct.Asin, containsArabic);

            // ProductNameAr must contain genuine Arabic text only. ProductNameEn is NEVER used as
            // a fallback - if this fetch didn't return a genuine Arabic title, ProductNameAr is
            // left exactly as it was before this run.
            if (!string.IsNullOrWhiteSpace(arabicName) && containsArabic)
            {
                product.ProductNameAr = arabicName;
                gotArabicName = true;
            }
            else
            {
                string reason = string.IsNullOrWhiteSpace(arabicName)
                    ? "ProductNameAr XPath: Not Found"
                    : "ProductNameAr XPath: Found but text contains no Arabic characters";

                _logger.LogInformation(
                    "Product {productId} | ASIN={asin} | Arabic page unavailable this fetch - ProductNameAr left " +
                    "untouched (no English fallback applied).\n" +
                    "Reason:\n" +
                    "HTML Language: {lang}\n" +
                    "Contains Arabic: {containsArabic}\n" +
                    "{reason}",
                    product.ProductId, storeProduct.Asin, htmlLang ?? "(none)", containsArabic, reason);
            }

            // 2) Image (full resolution) ---------------------------------------
            string? imageUrl = ParseImageUrl(doc);
            if (!string.IsNullOrWhiteSpace(imageUrl))
            {
                storeProduct.ImageUrl = imageUrl;
                gotImage = true;
            }
            else
            {
                _logger.LogWarning("Product {productId} | ASIN={asin}: image selector not found.",
                    product.ProductId, storeProduct.Asin);
            }

            // 3) Features / specs table (also feeds Brand + ModelNumber lookups below) -----
            var specs = ParseSpecs(doc);
            if (specs.Count > 0)
            {
                bool specsContainArabic = specs.Any(kvp => ContainsArabicText(kvp.Key) || ContainsArabicText(kvp.Value));
                string serializedSpecs = JsonSerializer.Serialize(specs, FeatureJsonOptions);

                if (specsContainArabic)
                {
                    // Genuine Arabic features from this fetch -> FeatureAr. FeatureEn left untouched.
                    product.FeatureAr = serializedSpecs;
                    gotFeatureAr = true;
                }
                else
                {
                    // English (or non-Arabic) features from this fetch -> FeatureEn. FeatureAr left untouched.
                    product.FeatureEn = serializedSpecs;
                    gotFeatureEn = true;
                }
            }
            else
            {
                _logger.LogWarning("Product {productId} | ASIN={asin}: features/specs table not found.",
                    product.ProductId, storeProduct.Asin);
            }

            // 4) Brand -----------------------------------------------------------
            string? brand = ParseBrand(doc, specs);
            if (!string.IsNullOrWhiteSpace(brand))
            {
                product.Brand = brand;
                gotBrand = true;
            }
            else
            {
                // No English brand found in this fetch. Product.Brand is deliberately left
                // untouched - if it already holds a valid English value from a previous run, it
                // is preserved; if it's empty, it stays empty. No retry fetch is triggered here.
                _logger.LogWarning("Product {productId} | ASIN={asin}: no English brand found in this fetch; Brand left unchanged.",
                    product.ProductId, storeProduct.Asin);
            }

            // 5) Model number ------------------------------------------------------
            string? modelNumber = ExtractModelNumber(doc, specs, product.ProductNameEn);
            if (!string.IsNullOrWhiteSpace(modelNumber))
            {
                product.ModelNumber = modelNumber;
                gotModel = true;
            }

            storeProduct.IsDetailsFetched = true;
            storeProduct.LastUpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Product {productId} | ASIN={asin}\n" +
                "Arabic Name {ar}\nBrand {brand}\nModel {model}\nImage {img}\nFeatureEn {featEn}\nFeatureAr {featAr}\nCompleted",
                product.ProductId, storeProduct.Asin,
                gotArabicName ? "✔" : "✘",
                gotBrand ? "✔" : "✘",
                gotModel ? "✔" : "✘",
                gotImage ? "✔" : "✘",
                gotFeatureEn ? "✔" : "✘",
                gotFeatureAr ? "✔" : "✘");

            _logger.LogInformation(
                "Product {productId} | ASIN={asin} | Final Diagnosis:\n" +
                "ZenRows Request:\n" +
                "Success: {success}\n" +
                "Status Code: {status}\n" +
                "Response Type: {responseType}\n" +
                "HTML Language: {htmlLang}\n" +
                "Contains Arabic: {containsArabic}\n" +
                "Arabic Name Found: {arabicFound}\n" +
                "Brand Found: {brandFound}\n" +
                "Model Found: {modelFound}\n" +
                "Image Found: {imageFound}\n" +
                "FeatureEn Found: {featureEnFound}\n" +
                "FeatureAr Found: {featureArFound}",
                product.ProductId, storeProduct.Asin,
                true, statusCode?.ToString() ?? "(none)", responseType,
                htmlLang ?? "(none)", containsArabic,
                gotArabicName, gotBrand, gotModel, gotImage, gotFeatureEn, gotFeatureAr);
        }

        // ===================================================================
        // Parsing helpers — HtmlAgilityPack only.
        // ===================================================================

        private static readonly string[] ProductTitleXPaths =
        {
            "//*[@id='productTitle']",
            "//span[@id='productTitle']",
            "//h1[@id='title']//span",
            "//*[@id='titleSection']//span[@id='productTitle']",
            "//*[@data-feature-name='title']//span[@id='productTitle']",
            "//*[@data-feature-name='title']//h1",
            "//div[@id='title_feature_div']//span",
        };

        private static string StripForcedEnglishLocale(string url)
        {
            return url.Replace("/-/en/", "/", StringComparison.OrdinalIgnoreCase);
        }

        private string? ParseProductNameAr(HtmlDocument doc)
        {
            foreach (var xpath in ProductTitleXPaths)
            {
                var node = doc.DocumentNode.SelectSingleNode(xpath);
                if (node == null) continue;

                string text = WebUtility.HtmlDecode(node.InnerText).Trim();
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }

            return null;
        }

        private string? ParseImageUrl(HtmlDocument doc)
        {
            var img = doc.DocumentNode.SelectSingleNode("//img[@id='landingImage']")
                      ?? doc.DocumentNode.SelectSingleNode("//*[@id='imgTagWrapperId']//img");

            if (img == null) return null;

            string? dynamicJson = img.GetAttributeValue("data-a-dynamic-image", null);
            if (!string.IsNullOrWhiteSpace(dynamicJson))
            {
                try
                {
                    using var jsonDoc = JsonDocument.Parse(dynamicJson);
                    string? bestUrl = null;
                    long bestArea = -1;

                    foreach (var prop in jsonDoc.RootElement.EnumerateObject())
                    {
                        var dims = prop.Value;
                        if (dims.ValueKind == JsonValueKind.Array && dims.GetArrayLength() == 2)
                        {
                            long w = dims[0].GetInt64();
                            long h = dims[1].GetInt64();
                            long area = w * h;
                            if (area > bestArea)
                            {
                                bestArea = area;
                                bestUrl = prop.Name;
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(bestUrl)) return bestUrl;
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Failed to parse data-a-dynamic-image JSON — falling back to src.");
                }
            }

            string? src = img.GetAttributeValue("data-old-hires", null);
            if (string.IsNullOrWhiteSpace(src)) src = img.GetAttributeValue("src", null);
            if (string.IsNullOrWhiteSpace(src)) return null;

            return Regex.Replace(src, @"\._[A-Za-z0-9,_]+_\.", ".");
        }

        private Dictionary<string, string> ParseSpecs(HtmlDocument doc)
        {
            var specs = new Dictionary<string, string>();

            var overviewRows = doc.DocumentNode.SelectNodes(
                "//table[contains(@class,'a-normal') and contains(@class,'a-spacing-micro')]//tr");

            if (overviewRows != null)
            {
                foreach (var row in overviewRows)
                {
                    var cells = row.SelectNodes("./td");
                    if (cells == null || cells.Count < 2) continue;

                    string key = WebUtility.HtmlDecode(cells[0].InnerText).Trim();
                    string value = WebUtility.HtmlDecode(cells[1].InnerText).Trim();

                    if (string.IsNullOrWhiteSpace(key))
                    {
                        var cls = row.GetAttributeValue("class", "");
                        var poClass = cls.Split(' ').FirstOrDefault(c => c.StartsWith("po-", StringComparison.OrdinalIgnoreCase));
                        key = poClass != null ? poClass.Substring(3).Replace('_', ' ') : string.Empty;
                    }

                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value) && !specs.ContainsKey(key))
                        specs[key] = value;
                }
            }

            var bulletItems = doc.DocumentNode.SelectNodes(
                "//*[@id='detailBullets_feature_div']//li//span[contains(@class,'a-list-item')]");

            if (bulletItems != null)
            {
                foreach (var item in bulletItems)
                {
                    var spans = item.SelectNodes("./span");
                    if (spans == null || spans.Count < 2) continue;

                    string key = WebUtility.HtmlDecode(spans[0].InnerText).Trim().TrimEnd(':', ' ', '\u200f', '\u200e');
                    string value = WebUtility.HtmlDecode(spans[1].InnerText).Trim();

                    if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(value) && !specs.ContainsKey(key))
                        specs[key] = value;
                }
            }

            return specs;
        }

        // ============================================================================
        // ParseBrand — REPLACE THIS EXISTING METHOD ONLY. Nothing else in this file's
        // logic changed as a result of the Brand fix (see the guard/call site above,
        // which was already updated separately for the ProductNameEn/ProductNameAr
        // audit item, but does NOT need any further change for Brand itself).
        //
        // Rules enforced here, in order:
        //   1) English Brand found (any tier)      -> return it.
        //   2) Arabic Brand found at a tier         -> reject it, keep trying the NEXT
        //                                              tier using only what's already
        //                                              in the current `doc`/`specs`
        //                                              (no new HTTP request).
        //   3) No English Brand found anywhere      -> return null. Caller leaves
        //                                              Product.Brand untouched, so any
        //                                              existing valid English value from
        //                                              a previous run is preserved, and
        //                                              an empty Brand stays empty.
        //   Never falls back to ProductNameAr/FeatureAr. Never makes another request.
        // ============================================================================
        private string? ParseBrand(HtmlDocument doc, Dictionary<string, string> specs)
        {
            // Tier 1: dedicated overview-table selector (tr.po-brand). Amazon renders this exact
            // cell in Arabic on Arabic-language fetches - only accept it if it's NOT Arabic.
            var node = doc.DocumentNode.SelectSingleNode(
                "//tr[contains(@class,'po-brand')]//span[contains(@class,'po-break-word')]");

            if (node != null)
            {
                string text = WebUtility.HtmlDecode(node.InnerText).Trim();
                if (!string.IsNullOrWhiteSpace(text) && !ContainsArabicText(text))
                    return text;
            }

            // Tier 2: the merged specs dictionary, English "Brand" key ONLY. The old Arabic-label
            // fallback key ("العلامة التجارية") has been removed — that key only ever appears on
            // Arabic-language fetches and can never yield an English value.
            var specKey = specs.Keys.FirstOrDefault(k => k.Equals("Brand", StringComparison.OrdinalIgnoreCase));
            if (specKey != null)
            {
                string text = specs[specKey];
                if (!string.IsNullOrWhiteSpace(text) && !ContainsArabicText(text))
                    return text;
            }

            // Tier 3: #bylineInfo. Only accepted if it's not Arabic.
            var byline = doc.DocumentNode.SelectSingleNode("//*[@id='bylineInfo']");
            if (byline != null)
            {
                string text = WebUtility.HtmlDecode(byline.InnerText).Trim();
                if (!string.IsNullOrWhiteSpace(text) && !ContainsArabicText(text))
                    return text;
            }

            // No English brand found anywhere in the current fetch's HTML. Do NOT trigger another
            // request, do NOT fall back to ProductNameAr/FeatureAr, do NOT return an Arabic value.
            return null;
        }

        private string? ExtractModelNumber(HtmlDocument doc, Dictionary<string, string> specs, string? productNameEn)
        {
            foreach (var candidateKey in ModelKeyCandidates)
            {
                var match = specs.Keys.FirstOrDefault(k => k.Trim().Equals(candidateKey, StringComparison.OrdinalIgnoreCase));
                if (match != null && !string.IsNullOrWhiteSpace(specs[match]))
                    return specs[match].Trim();
            }

            string? bulletMatch = TryExtractModelFromBulletLabel(doc);
            if (!string.IsNullOrWhiteSpace(bulletMatch))
                return bulletMatch;

            foreach (var xpath in ModelNumberXPaths)
            {
                var node = doc.DocumentNode.SelectSingleNode(xpath);
                if (node != null)
                {
                    string text = WebUtility.HtmlDecode(node.InnerText).Trim();
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }

            if (string.IsNullOrWhiteSpace(productNameEn)) return null;

            string? best = null;
            foreach (Match m in AlnumToken.Matches(productNameEn))
            {
                string token = m.Value.Trim('-');
                if (token.Length <= 5) continue;
                if (!token.Any(char.IsLetter) || !token.Any(char.IsDigit)) continue;
                if (UnitLikeToken.IsMatch(token)) continue;

                if (best == null || token.Length > best.Length)
                    best = token;
            }

            return best;
        }

        private string? TryExtractModelFromBulletLabel(HtmlDocument doc)
        {
            var items = doc.DocumentNode.SelectNodes("//span[contains(@class,'a-list-item')]");
            if (items == null) return null;

            foreach (var item in items)
            {
                var spans = item.SelectNodes("./span");
                if (spans == null || spans.Count < 2) continue;

                string label = WebUtility.HtmlDecode(spans[0].InnerText).Trim().TrimEnd(':', ' ', '\u200f', '\u200e');
                if (string.IsNullOrWhiteSpace(label)) continue;

                bool isModelLabel = ModelKeyCandidates.Any(k =>
                    label.Equals(k, StringComparison.OrdinalIgnoreCase) ||
                    label.Contains(k, StringComparison.OrdinalIgnoreCase));

                if (!isModelLabel) continue;

                string value = WebUtility.HtmlDecode(spans[1].InnerText).Trim();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }

            return null;
        }
    }
}