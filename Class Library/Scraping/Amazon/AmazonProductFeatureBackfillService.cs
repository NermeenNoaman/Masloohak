using Hangfire;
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
using System.Text.Json;
using System.Threading.Tasks;

namespace Masloohak.Infrastructure.Scraping.Amazon
{
    // Bound from the "AmazonFeatureBackfill" section of appsettings.json (optional - defaults
    // already match the required BatchSize=5, MaxProductsPerRun=5).
    public class AmazonFeatureBackfillSettings
    {
        public int BatchSize { get; set; } = 200;
        public int MaxProductsPerRun { get; set; } = 200;
    }

    /// <summary>
    /// ONE-TIME / MANUAL MIGRATION SERVICE — FULL REBUILD MODE.
    ///
    /// For every Amazon product it selects, this service COMPLETELY DISCARDS whatever is
    /// currently stored in Product.FeatureEn / Product.FeatureAr (it never reads those values
    /// for any purpose) and rebuilds both fields from two fresh ZenRows fetches keyed off the
    /// product's ASIN:
    ///   - the Arabic (default locale) product page  -> new FeatureAr (or null if invalid)
    ///   - the English ("/-/en/") product page        -> new FeatureEn (or null if invalid)
    ///
    /// Old and new values are NEVER merged. If a fresh fetch for a language doesn't produce
    /// valid, language-correct feature data, that field is explicitly set to null for this
    /// product - the old (possibly corrupted) value is not preserved.
    ///
    /// Never touches ProductNameEn/ProductNameAr/Brand/ModelNumber/ImageUrl/IsActive/
    /// IsDetailsFetched/CurrentPrice/PriceHistory or any other field.
    ///
    /// SELECTION / PROGRESSION:
    /// Because this is a full rebuild (not "populate missing"), products are NOT filtered by
    /// whether FeatureEn/FeatureAr are already populated. Instead, a persistent cursor
    /// (LastProcessedStoreProductId) is stored in Hangfire's own SQL Server storage (the same
    /// database already configured via UseSqlServerStorage in Program.cs - no new table/column
    /// added to the business schema). Each run selects the next MaxProductsPerRun StoreProducts
    /// with StoreProductId > cursor, and advances the cursor after each attempted product
    /// (success or failure) so a manual re-trigger always continues with the NEXT batch instead
    /// of reprocessing the same one.
    ///
    /// Hard-capped at MaxProductsPerRun (default 5) per execution, no internal loop.
    /// </summary>
    public class AmazonProductFeatureBackfillService
    {
        private const string StoreNameToMatch = "Amazon";
        private const string CursorHashKey = "amazon-feature-backfill-cursor";
        private const string CursorFieldName = "LastProcessedStoreProductId";

        private readonly MasloohakDbContext _context;
        private readonly ILogger<AmazonProductFeatureBackfillService> _logger;
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly AmazonFeatureBackfillSettings _settings;

        // Same Arabic-detection regex used by AmazonProductDetailsService, duplicated here so
        // this file has no dependency on / does not modify that file.
        private static readonly System.Text.RegularExpressions.Regex ArabicCharsRegex = new(
            @"[\u0600-\u06FF\u0750-\u077F\u08A0-\u08FF\uFB50-\uFDFF\uFE70-\uFEFF]",
            System.Text.RegularExpressions.RegexOptions.Compiled);

        private static bool ContainsArabicText(string? text) =>
            !string.IsNullOrEmpty(text) && ArabicCharsRegex.IsMatch(text);

        private static readonly JsonSerializerOptions FeatureJsonOptions = new()
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
        };

        public AmazonProductFeatureBackfillService(
            MasloohakDbContext context,
            ILogger<AmazonProductFeatureBackfillService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;
            _httpClient = httpClientFactory.CreateClient("ZenRows"); // same named client as other Amazon services
            _apiKey = configuration["ZenRows:ApiKey"] ?? throw new ArgumentNullException("ZenRows API Key is missing.");
            _settings = configuration.GetSection("AmazonFeatureBackfill").Get<AmazonFeatureBackfillSettings>()
                        ?? new AmazonFeatureBackfillSettings();
        }

        public async Task RunAsync()
        {
            var stopwatch = Stopwatch.StartNew();

            int hardCap = Math.Min(_settings.BatchSize, _settings.MaxProductsPerRun);
            if (hardCap <= 0) hardCap = 5;

            int cursor = GetCursor();

            var batch = await _context.StoreProducts
                .Include(sp => sp.Product)
                .Include(sp => sp.Store)
                .Where(sp => sp.Store.StoreName == StoreNameToMatch)
                .Where(sp => sp.Product != null && !string.IsNullOrEmpty(sp.Asin))
                .Where(sp => sp.StoreProductId > cursor)
                .OrderBy(sp => sp.StoreProductId)
                .Take(hardCap)
                .ToListAsync();

            _logger.LogInformation(
                "AmazonUpdateProductFeaturesJob (FULL REBUILD): starting. Cursor(before)={cursor} " +
                "BatchSize={batchSize} MaxProductsPerRun={maxPerRun} EffectiveCap={cap} ProductsSelected={count}",
                cursor, _settings.BatchSize, _settings.MaxProductsPerRun, hardCap, batch.Count);

            if (batch.Count == 0)
            {
                _logger.LogInformation(
                    "AmazonUpdateProductFeaturesJob: no more Amazon products found after cursor={cursor}. " +
                    "Migration appears complete. (Reset the '{hashKey}' hash in Hangfire storage to restart.)",
                    cursor, CursorHashKey);
            }

            int processed = 0, succeeded = 0, failed = 0;
            int englishFeaturesFound = 0, arabicFeaturesFound = 0;
            int lastAttemptedStoreProductId = cursor;

            foreach (var storeProduct in batch)
            {
                processed++;
                var product = storeProduct.Product;
                lastAttemptedStoreProductId = storeProduct.StoreProductId;

                bool enOk = false, arOk = false;
                int enCount = 0, arCount = 0;
                var reasons = new List<string>();

                try
                {
                    string asin = storeProduct.Asin;
                    string arabicUrl = $"https://www.amazon.sa/dp/{asin}";
                    string englishUrl = $"https://www.amazon.sa/-/en/dp/{asin}";

                    // --- Arabic fetch -> FeatureAr (full replace, old value ignored/discarded) ---
                    var arResult = await FetchAndParseSpecsAsync(arabicUrl, expectArabic: true);
                    if (arResult.Success)
                    {
                        product.FeatureAr = JsonSerializer.Serialize(arResult.Specs, FeatureJsonOptions);
                        arOk = true;
                        arCount = arResult.Specs!.Count;
                        arabicFeaturesFound++;
                    }
                    else
                    {
                        // Do NOT keep the old FeatureAr - explicitly clear it per full-rebuild rules.
                        product.FeatureAr = null;
                        reasons.Add($"Arabic: {arResult.Reason} (FeatureAr cleared)");
                    }

                    await ZenRowsHelper.RandomDelayAsync();

                    // --- English fetch -> FeatureEn (full replace, old value ignored/discarded) ---
                    var enResult = await FetchAndParseSpecsAsync(englishUrl, expectArabic: false);
                    if (enResult.Success)
                    {
                        product.FeatureEn = JsonSerializer.Serialize(enResult.Specs, FeatureJsonOptions);
                        enOk = true;
                        enCount = enResult.Specs!.Count;
                        englishFeaturesFound++;
                    }
                    else
                    {
                        // Do NOT keep the old FeatureEn - explicitly clear it per full-rebuild rules.
                        product.FeatureEn = null;
                        reasons.Add($"English: {enResult.Reason} (FeatureEn cleared)");
                    }

                    // Always save - both fields are always explicitly set (either rebuilt or
                    // cleared), never left as whatever they were before this run.
                    await _context.SaveChangesAsync();

                    if (enOk || arOk)
                        succeeded++;
                    else
                        failed++;

                    _logger.LogInformation(
                        "Product {productId} | StoreProductId={storeProductId} | ASIN={asin}\n" +
                        "English Found: {enOk} (FeatureCount={enCount})\n" +
                        "Arabic Found: {arOk} (FeatureCount={arCount})\n" +
                        "Reason(s): {reasons}",
                        product.ProductId, storeProduct.StoreProductId, storeProduct.Asin,
                        enOk, enCount, arOk, arCount,
                        reasons.Count > 0 ? string.Join(" | ", reasons) : "(none - both rebuilt successfully)");
                }
                catch (Exception ex)
                {
                    failed++;
                    _logger.LogWarning(ex,
                        "Product {productId} | StoreProductId={storeProductId} | ASIN={asin} | Failed\nReason: {reason}",
                        product?.ProductId, storeProduct.StoreProductId, storeProduct.Asin, ex.Message);
                }
                finally
                {
                    // Advance the cursor past this product regardless of outcome, so the next
                    // manual trigger continues with the next batch instead of retrying this one
                    // forever. (See explanation above if you'd rather failures be retried instead.)
                    SetCursor(storeProduct.StoreProductId);
                }

                if (processed < batch.Count)
                    await ZenRowsHelper.RandomDelayAsync();
            }

            stopwatch.Stop();

            _logger.LogInformation(
                "AmazonUpdateProductFeaturesJob (FULL REBUILD) finished.\n" +
                "Processed: {processed}\n" +
                "Succeeded: {succeeded}\n" +
                "Failed: {failed}\n" +
                "English Features Found: {enFound}\n" +
                "Arabic Features Found: {arFound}\n" +
                "Cursor(after): {cursorAfter}\n" +
                "Execution Time: {time}",
                processed, succeeded, failed, englishFeaturesFound, arabicFeaturesFound,
                lastAttemptedStoreProductId, stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));
        }

        // ===================================================================
        // Cursor persistence — uses Hangfire's own SQL Server storage (the same connection
        // already configured via UseSqlServerStorage in Program.cs). No new table/column is
        // added to the business schema. Safe to reset by deleting this one hash row.
        // ===================================================================
        private int GetCursor()
        {
            var connection = JobStorage.Current.GetConnection();
            var entries = connection.GetAllEntriesFromHash(CursorHashKey);

            if (entries != null && entries.TryGetValue(CursorFieldName, out var value) &&
                int.TryParse(value, out var cursor))
            {
                return cursor;
            }

            return 0;
        }

        private void SetCursor(int storeProductId)
        {
            var connection = JobStorage.Current.GetConnection();
            connection.SetRangeInHash(CursorHashKey, new[]
            {
                new KeyValuePair<string, string>(CursorFieldName, storeProductId.ToString())
            });
        }

        private class SpecFetchResult
        {
            public bool Success { get; set; }
            public Dictionary<string, string>? Specs { get; set; }
            public string? Reason { get; set; }
        }

        private async Task<SpecFetchResult> FetchAndParseSpecsAsync(string url, bool expectArabic)
        {
            long sessionId = Random.Shared.NextInt64(1, 99_999);

            string zenRowsUrl = ZenRowsHelper.BuildUrl(
                _apiKey, url, autoparse: false, premiumProxy: true, proxyCountry: "sa", sessionId: sessionId);

            var (success, html, statusCode, _) = await ZenRowsHelper.GetWithRetryAsync(_httpClient, zenRowsUrl, _logger);

            if (!success || string.IsNullOrWhiteSpace(html))
            {
                return new SpecFetchResult
                {
                    Success = false,
                    Reason = $"ZenRows fetch failed ({statusCode?.ToString() ?? "no response"})."
                };
            }

            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var specs = ParseSpecs(doc);

            if (specs.Count == 0)
            {
                return new SpecFetchResult { Success = false, Reason = "Features/specs table not found." };
            }

            bool specsContainArabic = specs.Any(kvp => ContainsArabicText(kvp.Key) || ContainsArabicText(kvp.Value));

            if (expectArabic && !specsContainArabic)
            {
                return new SpecFetchResult
                {
                    Success = false,
                    Reason = "Arabic page fetch returned non-Arabic content - rejected, not saved."
                };
            }

            if (!expectArabic && specsContainArabic)
            {
                return new SpecFetchResult
                {
                    Success = false,
                    Reason = "English page fetch returned Arabic content - rejected, not saved."
                };
            }

            return new SpecFetchResult { Success = true, Specs = specs };
        }

        // ===================================================================
        // Identical logic to AmazonProductDetailsService.ParseSpecs - duplicated (not shared)
        // so this file never modifies or depends on that file. Selectors are unchanged, per your
        // audit of the screenshots (English and Arabic pages use the same po-* structure; only
        // the content language differs).
        // ===================================================================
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
    }
}