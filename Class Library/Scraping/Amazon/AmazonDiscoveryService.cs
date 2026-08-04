using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Class_Library.Scraping.Amazon
{
    // Bound from the "AmazonDiscovery" section of appsettings.json.
    // Defaults here are only a safety net for local/dev environments that haven't
    // added the section yet - the primary source of truth is configuration, not this class.
    public class AmazonDiscoverySettings
    {
        public int MaxPagesPerKeyword { get; set; } = 20;
        public decimal MinimumPrice { get; set; } = 999m;
        public List<string> SearchKeywords { get; set; } = new()
        {
            "split air conditioner",
            "مكيف سبليت",
            "مكيف اسبيلت جداري",
            "split inverter air conditioner",
            "مكيف سبليت انفرتر",
        };
    }

    public class AmazonDiscoveryService : IScraperService
    {
        // Fallback used only if the DB lookup below fails (e.g. category was renamed/removed).
        private const int FallbackCategoryId = 5;
        private const string CategoryNameToMatch = "Air Conditioners"; // TODO: confirm this matches Category.Name in your DB
        private const string StoreNameToMatch = "Amazon"; // TODO: confirm this matches Store.StoreName in your DB

        // Cached across calls within the app's lifetime to avoid hitting the DB on every job run.
        // Static + SemaphoreSlim because Hangfire can run this concurrently across multiple workers.
        private static int? _cachedCategoryId;
        private static int? _cachedStoreId;
        private static readonly SemaphoreSlim _cacheLock = new SemaphoreSlim(1, 1);

        // ------------------------------------------------------------------
        // NOTE (experiment): if UpdatePrice already has its own Basic->Protected
        // fallback helpers (e.g. "ShouldEscalateToProtected", "BuildZenRowsUrl"),
        // pull those into a shared internal class (e.g. ZenRowsFallbackHelper) and
        // have BOTH services call it, instead of each keeping its own copy.
        // Kept local here for the experiment so it's easy to isolate/measure.
        // ------------------------------------------------------------------
        private static readonly string[] CaptchaIndicators = new[]
        {
            "captcha",
            "robot check",
            "type the characters you see",
            "enter the characters you see",
            "to discuss automated access to amazon data"
        };

        // ------------------------------------------------------------------
        // Rough ZenRows credit costs used ONLY to print an estimate at the end of the run
        // (see "Credits Saved Estimate" in the log). These are placeholder numbers based on
        // typical ZenRows pricing (Basic ~1 credit, Premium/Protected proxy ~10 credits) -
        // adjust them to match your actual ZenRows plan if it differs.
        // ------------------------------------------------------------------
        private const int BasicCreditCost = 1;
        private const int ProtectedCreditCost = 10;

        private readonly MasloohakDbContext _context;
        private readonly ILogger<AmazonDiscoveryService> _logger;
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly AmazonDiscoverySettings _settings;

        public AmazonDiscoveryService(MasloohakDbContext context, ILogger<AmazonDiscoveryService> logger, IConfiguration configuration, IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;
            // Named client so ZenRows-specific settings (timeout, headers, etc.) can be configured
            // centrally in Program.cs instead of being duplicated per service instance.
            _httpClient = httpClientFactory.CreateClient("ZenRows");
            _apiKey = configuration["ZenRows:ApiKey"] ?? throw new ArgumentNullException("ZenRows API Key is missing.");

            _settings = configuration.GetSection("AmazonDiscovery").Get<AmazonDiscoverySettings>() ?? new AmazonDiscoverySettings();
            if (_settings.SearchKeywords == null || _settings.SearchKeywords.Count == 0)
            {
                _logger.LogWarning("AmazonDiscovery:SearchKeywords is missing or empty in configuration. Falling back to the built-in default keyword list.");
                _settings.SearchKeywords = new AmazonDiscoverySettings().SearchKeywords;
            }
        }

        public async Task<string> DebugZenRowsResponseAsync()
        {
            string url = "https://www.amazon.sa/s?k=split+air+conditioner";
            string zenRowsUrl = $"https://api.zenrows.com/v1/?apikey={_apiKey}&url={Uri.EscapeDataString(url)}&autoparse=true&premium_proxy=true";

            var response = await _httpClient.GetAsync(zenRowsUrl);
            var json = await response.Content.ReadAsStringAsync();

            _logger.LogInformation("=== ZenRows Status: {status} ===", response.StatusCode);
            _logger.LogInformation("=== ZenRows Raw Response ===\n{json}", json);

            return json;
        }

        // Resolves the "Air Conditioners" CategoryId once and caches it for subsequent calls.
        // Falls back to FallbackCategoryId if the category can't be found, so the job never hard-fails on this.
        private async Task<int> GetCategoryIdAsync()
        {
            if (_cachedCategoryId.HasValue) return _cachedCategoryId.Value;

            await _cacheLock.WaitAsync();
            try
            {
                if (_cachedCategoryId.HasValue) return _cachedCategoryId.Value;

                var category = await _context.Categories
                    .Where(c => c.Name == CategoryNameToMatch)
                    .Select(c => new { c.CategoryId })
                    .FirstOrDefaultAsync();

                if (category == null)
                {
                    _logger.LogWarning("Category '{name}' not found in DB. Falling back to CategoryId={id}.", CategoryNameToMatch, FallbackCategoryId);
                    _cachedCategoryId = FallbackCategoryId;
                }
                else
                {
                    _cachedCategoryId = category.CategoryId;
                }
                return _cachedCategoryId.Value;
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        // Resolves the "Amazon" StoreId once and caches it. Falls back to 1 if not found.
        private async Task<int> GetStoreIdAsync()
        {
            if (_cachedStoreId.HasValue) return _cachedStoreId.Value;

            await _cacheLock.WaitAsync();
            try
            {
                if (_cachedStoreId.HasValue) return _cachedStoreId.Value;

                var store = await _context.Stores
                    .Where(s => s.StoreName == StoreNameToMatch)
                    .Select(s => new { s.StoreId })
                    .FirstOrDefaultAsync();

                if (store == null)
                {
                    _logger.LogWarning("Store '{name}' not found in DB. Falling back to StoreId=1.", StoreNameToMatch);
                    _cachedStoreId = 1;
                }
                else
                {
                    _cachedStoreId = store.StoreId;
                }
                return _cachedStoreId.Value;
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        public async Task DiscoverProductsAsync()
        {
            var stopwatch = Stopwatch.StartNew();

            // --- Basic/Protected experiment counters (see Discovery Summary at the end) ---
            int basicRequests = 0;
            int protectedRequests = 0;
            int escalatedRequests = 0;

            try
            {
                // ==========================================================================
                // EXPERIMENT / TEST MODE (TEMPORARY):
                // Only the first configured keyword is processed, to isolate and measure
                // ZenRows credit consumption for the Basic->Protected fallback strategy.
                // Remove this ".Take(1)" once the experiment validates the approach and the
                // strategy is enabled for all keywords.
                // ==========================================================================
                var keywordsToProcess = _settings.SearchKeywords.Take(1).ToList();

                _logger.LogInformation(
                    "Amazon Discovery Job started [TEST MODE: single keyword]. Keywords configured: {configuredCount}, Keywords this run: {runCount}, MaxPagesPerKeyword: {maxPages}, MinimumPrice: {minPrice} SAR",
                    _settings.SearchKeywords.Count, keywordsToProcess.Count, _settings.MaxPagesPerKeyword, _settings.MinimumPrice);

                // Resolved BEFORE the duplicate-detection queries below, since those queries now
                // need storeId to correctly scope duplicate detection to Amazon's own store only
                // (a product sharing the same ASIN on a different store must never be treated as
                // a duplicate of this one).
                int categoryId = await GetCategoryIdAsync();
                int storeId = await GetStoreIdAsync();

                // Loaded once, scoped to THIS store only (fix: duplicate/reactivation detection
                // must never look across all StoreProducts in the DB, only this store's rows).
                // Includes Product so a duplicate hit further down can update the existing
                // Product's data directly instead of creating a new one, and so the non-Split
                // reactivation-guard below can inspect the stored ProductNameEn/ProductNameAr.
                var existingStoreProductsByAsin = await _context.StoreProducts
                    .Where(sp => sp.StoreId == storeId)
                    .Include(sp => sp.Product)
                    .ToDictionaryAsync(sp => sp.Asin, sp => sp);

                // Seeded with ASINs already in the DB for THIS store, so previously discovered
                // products are correctly treated as duplicates and never re-processed - this is
                // the SAME HashSet used across every keyword and every page, so it also dedupes a
                // product that shows up under multiple keywords (e.g. "split air conditioner" AND
                // "18000 BTU").
                var discoveredAsins = existingStoreProductsByAsin.Keys.ToHashSet();

                // Previously-inactive products (e.g. AmazonPriceService marked them out-of-stock:
                // CurrentPrice=0, IsActive=false) that this run can automatically reactivate if the
                // same ASIN shows up again with a real price. Tracked by the same DbContext, so any
                // changes made to entries in this dictionary are picked up by the ordinary
                // SaveChangesAsync() calls further below - no separate save path needed for them.
                var inactiveStoreProductsByAsin = existingStoreProductsByAsin
                    .Where(kvp => !kvp.Value.IsActive)
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

                // --- Statistics (mandatory end-of-run report) ---
                int keywordsSearched = 0;
                int pagesCrawled = 0;
                int productsSeen = 0;
                int duplicateAsins = 0;
                int uniqueProducts = 0;
                int skippedBelowMinPrice = 0;
                int skippedNoAsin = 0;
                int totalSaved = 0;
                int reactivatedProducts = 0;
                int skippedNonSplitNewProducts = 0;      // new products classified as non-Split at discovery
                int blockedReactivationsNonSplit = 0;    // previously-inactive ASINs blocked from reactivating

                foreach (var keyword in keywordsToProcess)
                {
                    keywordsSearched++;
                    int page = 1;

                    // Scoped to THIS keyword only. Saved to the DB as soon as the keyword's pages
                    // are done, instead of accumulating across all keywords in memory. This is
                    // the fix for the crash/kill data-loss issue: if the process dies on a later
                    // keyword, everything found for earlier keywords is already safely in the database.
                    var keywordProducts = new List<(Product product, StoreProduct storeProduct)>();
                    int keywordReactivatedCount = 0; // reactivations found for this keyword only
                    int keywordDuplicatesUpdated = 0; // existing (this-store) duplicates refreshed for this keyword only
                    int keywordPagesCrawled = 0; // pages successfully crawled for THIS keyword only
                    bool keywordEscalatedAny = false; // did any page for this keyword need Protected?

                    while (page <= _settings.MaxPagesPerKeyword)
                    {
                        string pageUrl = BuildSearchPageUrl(keyword, page);

                        _logger.LogInformation(
                            "Discovery Request:\nKeyword: {keyword}\nPage: {page}\nMode: Basic",
                            keyword, page);

                        var fetchResult = await FetchSearchPageWithFallbackAsync(keyword, page, pageUrl);

                        basicRequests++;
                        if (fetchResult.Escalated)
                        {
                            escalatedRequests++;
                            protectedRequests++;
                            keywordEscalatedAny = true;
                        }

                        if (!fetchResult.Success)
                        {
                            _logger.LogError(
                                "Keyword '{keyword}' page {page}: request failed even after fallback attempt ({finalMode}): {status} | Body: {body}",
                                keyword, page, fetchResult.FinalMode, fetchResult.StatusCode, Truncate(fetchResult.Body ?? "", 500));
                            break; // move on to the next keyword rather than retrying forever on this one
                        }

                        string json = fetchResult.Body!;
                        pagesCrawled++;
                        keywordPagesCrawled++;

                        using var doc = JsonDocument.Parse(json);
                        var items = ExtractItemsArray(doc.RootElement);

                        if (items == null || items.Count == 0)
                        {
                            _logger.LogInformation("Keyword '{keyword}' page {page}: no products found. Moving to next keyword.", keyword, page);
                            break;
                        }

                        // Sanity check: ZenRows autoparse sometimes ignores &page= and returns page 1 again.
                        string firstAsinOnPage = GetStringFlexible(items[0], "asin", "ASIN") ?? "(none)";
                        _logger.LogInformation(
                            "Keyword '{keyword}' | Page {page} | Mode: {mode} | Items: {count} | First ASIN: {firstAsin}",
                            keyword, page, fetchResult.FinalMode, items.Count, firstAsinOnPage);

                        foreach (var item in items)
                        {
                            productsSeen++;

                            string productUrl = GetStringFlexible(item, "url", "link");
                            string asin = GetStringFlexible(item, "asin", "ASIN");
                            if (string.IsNullOrEmpty(asin))
                                asin = ExtractAsinFromUrl(productUrl);

                            if (string.IsNullOrEmpty(asin))
                            {
                                skippedNoAsin++;
                                continue;
                            }

                            // Reactivation: this ASIN was previously marked inactive (e.g.
                            // AmazonPriceService found it temporarily out of stock: CurrentPrice=0,
                            // IsActive=false). If Amazon is showing a real price for it again in this
                            // scrape, bring it back instead of leaving it inactive forever. This does
                            // NOT affect any ASIN that isn't already inactive - everything else falls
                            // through to the existing duplicate/new-product logic below, unchanged.
                            if (inactiveStoreProductsByAsin.TryGetValue(asin, out var inactiveStoreProduct))
                            {
                                // GUARD (required): never let a clearly non-Split AC be reactivated,
                                // even if Amazon shows a valid price for it again. Classify using
                                // BOTH the freshly scraped title (falling back to the stored English
                                // name) AND the stored Arabic name, via the language-aware overload -
                                // either field independently showing clear non-Split evidence blocks
                                // reactivation.
                                string? reactivationTitleEn = GetStringFlexible(item, "title", "name")
                                    ?? inactiveStoreProduct.Product?.ProductNameEn;
                                string? reactivationTitleAr = inactiveStoreProduct.Product?.ProductNameAr;
                                bool isNonSplitReactivation = AmazonProductTypeClassifier.IsDefinitelyNonSplitAc(
                                    reactivationTitleEn, reactivationTitleAr);

                                if (isNonSplitReactivation)
                                {
                                    // Do NOT set IsActive = true. Stop trying to reactivate this ASIN
                                    // again later in this same run, but leave it in
                                    // existingStoreProductsByAsin so it still falls through to the
                                    // duplicate-update block below (price/title/url can still refresh,
                                    // IsActive stays false, nothing else is cleared).
                                    inactiveStoreProductsByAsin.Remove(asin);
                                    blockedReactivationsNonSplit++;

                                    _logger.LogInformation(
                                        "ASIN {asin}: classified as non-Split AC (EN='{titleEn}', AR='{titleAr}') - reactivation blocked, IsActive remains false.",
                                        asin, reactivationTitleEn ?? "(none)", reactivationTitleAr ?? "(none)");
                                    // Deliberately NOT `continue`-ing here: falls through to the
                                    // existing duplicate-update logic below.
                                }
                                else
                                {
                                    decimal reactivatedPrice = GetPriceFlexible(item);
                                    if (reactivatedPrice > 0)
                                    {
                                        inactiveStoreProduct.CurrentPrice = reactivatedPrice;
                                        inactiveStoreProduct.IsActive = true;
                                        inactiveStoreProduct.LastUpdatedAt = DateTime.UtcNow;

                                        // Keep PriceHistory consistent with how AmazonPriceService always
                                        // logs a row whenever CurrentPrice changes - a reactivation is
                                        // exactly that (0 -> a real price again).
                                        await _context.PriceHistories.AddAsync(new PriceHistory
                                        {
                                            StoreProductId = inactiveStoreProduct.StoreProductId,
                                            Price = reactivatedPrice,
                                            RecordedAt = DateTime.UtcNow
                                        });

                                        // Don't try to reactivate this ASIN again if it shows up under
                                        // another keyword/page later in this same run.
                                        inactiveStoreProductsByAsin.Remove(asin);

                                        reactivatedProducts++;
                                        keywordReactivatedCount++;
                                        continue;
                                    }
                                    // Still no valid price for this previously-inactive product - fall
                                    // through to the duplicate-update logic below (existingStoreProductsByAsin
                                    // still contains this ASIN, so it's updated in place rather than
                                    // reactivated).
                                }
                            }

                            // Product already exists for THIS store (found in a previous Discovery
                            // run). Per the client's requirement: never create a new Product/
                            // StoreProduct for it and never just skip it either - refresh the
                            // existing Product's data and the existing StoreProduct instead.
                            if (existingStoreProductsByAsin.TryGetValue(asin, out var existingStoreProductForUpdate))
                            {
                                duplicateAsins++;
                                keywordDuplicatesUpdated++;

                                var existingProduct = existingStoreProductForUpdate.Product;

                                // Only "title"/"name" are confirmed keys in this JSON shape (they're
                                // the same keys already relied on elsewhere in this file, e.g. when
                                // creating a brand-new product below). Brand/Features/ProductNameAr are
                                // NOT reliably present in Amazon's search-results JSON, so they are
                                // deliberately never guessed at or updated here - if the value isn't
                                // actually in the JSON, the existing DB value is left untouched. This
                                // writes to ProductNameEn ONLY - it must never be written into
                                // ProductNameAr, since this JSON key is English/search-result text.
                                string? newTitle = GetStringFlexible(item, "title", "name");

                                if (existingProduct != null && !string.IsNullOrWhiteSpace(newTitle))
                                {
                                    existingProduct.ProductNameEn = newTitle;
                                }

                                decimal refreshedPrice = GetPriceFlexible(item);
                                if (refreshedPrice > 0 && refreshedPrice != existingStoreProductForUpdate.CurrentPrice)
                                {
                                    await _context.PriceHistories.AddAsync(new PriceHistory
                                    {
                                        StoreProductId = existingStoreProductForUpdate.StoreProductId,
                                        Price = refreshedPrice,
                                        RecordedAt = DateTime.UtcNow
                                    });
                                    existingStoreProductForUpdate.CurrentPrice = refreshedPrice;
                                }

                                if (!string.IsNullOrEmpty(productUrl))
                                    existingStoreProductForUpdate.OriginalUrl = productUrl;

                                existingStoreProductForUpdate.LastUpdatedAt = DateTime.UtcNow;

                                // LastPriceCheck is deliberately left untouched here - that column
                                // is AmazonPriceService's responsibility alone. IsActive is also
                                // deliberately left untouched here - a non-Split product that fell
                                // through from the reactivation guard above must stay inactive.
                                continue;
                            }

                            // HashSet.Add returns false if the ASIN was already added earlier THIS
                            // run (e.g. under another keyword/page, before it was persisted) - covers
                            // in-memory, not-yet-saved duplicates that existingStoreProductsByAsin
                            // can't see yet.
                            if (!discoveredAsins.Add(asin))
                            {
                                duplicateAsins++;
                                continue;
                            }

                            uniqueProducts++;

                            decimal price = GetPriceFlexible(item);
                            if (price < _settings.MinimumPrice)
                            {
                                skippedBelowMinPrice++;
                                continue; // likely an accessory/spare part, not an actual split AC
                            }

                            string title = GetStringFlexible(item, "title", "name") ?? "No Title";

                            // GUARD (required): a clearly non-Split AC found for the first time is
                            // still saved (never delete/skip the record entirely), but it is saved
                            // inactive and marked as "details already fetched" so it never enters the
                            // normal Split-AC detail-scraping pipeline. Only one text source exists
                            // here (no ProductNameAr yet - the Product row doesn't exist until below),
                            // so the single-argument classifier overload is used.
                            bool isNonSplitNewProduct = AmazonProductTypeClassifier.IsDefinitelyNonSplitAc(title);

                            // Prefer the URL ZenRows actually returned over a hand-built one, since the
                            // constructed https://www.amazon.sa/dp/{asin} form isn't always canonical.
                            string originalUrl = !string.IsNullOrEmpty(productUrl) ? productUrl : $"https://www.amazon.sa/dp/{asin}";

                            // ProductNameEn = this scraped title (English/search-result text).
                            // ProductNameAr intentionally left empty - Discovery must not guess an
                            // Arabic name; only a genuine Arabic-page fetch (ProductDetails) may ever
                            // populate ProductNameAr.
                            var product = new Product
                            {
                                ProductNameEn = title,
                                ProductNameAr = "", // Left for UpdateProductDetailsJob - discovery must not scrape this
                                CategoryId = categoryId, // Required by the DB's FK constraint, even though not listed in the discovery spec
                                CreatedAt = DateTime.UtcNow
                            };

                            var storeProduct = new StoreProduct
                            {
                                Asin = asin,
                                StoreId = storeId,
                                OriginalUrl = originalUrl,
                                CurrentPrice = price,
                                IsActive = !isNonSplitNewProduct,
                                // Non-Split products are marked as "details already fetched" so they
                                // are never picked up by AmazonUpdateDetailsJob - Split products keep
                                // the normal false/pending behavior, unchanged.
                                IsDetailsFetched = isNonSplitNewProduct,
                                LastUpdatedAt = DateTime.UtcNow
                                // ImageUrl intentionally NOT set here - that's UpdateProductDetailsJob's job
                            };

                            if (isNonSplitNewProduct)
                            {
                                skippedNonSplitNewProducts++;
                                _logger.LogInformation(
                                    "ASIN {asin}: classified as non-Split AC ('{title}') at discovery - saved with IsActive=false, detail scraping skipped.",
                                    asin, title);
                            }

                            keywordProducts.Add((product, storeProduct));
                        }

                        page++;

                        // Small randomized delay between page requests so we don't fire dozens of
                        // requests back-to-back across all keywords - keeps ZenRows credit usage
                        // and request pattern reasonable.
                        if (page <= _settings.MaxPagesPerKeyword)
                        {
                            int delayMs = Random.Shared.Next(2000, 4000);
                            await Task.Delay(delayMs);
                        }
                    }

                    if (!keywordEscalatedAny)
                    {
                        _logger.LogInformation(
                            "Discovery Basic succeeded.\nKeyword = {keyword}\nPages Crawled = {pagesCrawled}\nNo Protected escalation required.",
                            keyword, keywordPagesCrawled);
                    }

                    // --- Save THIS keyword's results now, instead of waiting for all keywords to
                    // finish. If the process crashes/gets killed on a later keyword, everything found
                    // up to this point is already committed to the database. Also covers any
                    // reactivations or duplicate-updates found for this keyword, even if it found
                    // zero brand-new products. ---
                    if (keywordProducts.Count > 0 || keywordReactivatedCount > 0 || keywordDuplicatesUpdated > 0)
                    {
                        try
                        {
                            using var transaction = await _context.Database.BeginTransactionAsync();
                            try
                            {
                                foreach (var (product, _) in keywordProducts)
                                {
                                    await _context.Products.AddAsync(product);
                                }
                                await _context.SaveChangesAsync(); // All Products now have their generated IDs (also persists any reactivated/updated StoreProducts tracked above)

                                foreach (var (product, storeProduct) in keywordProducts)
                                {
                                    storeProduct.ProductId = product.ProductId;
                                    await _context.StoreProducts.AddAsync(storeProduct);
                                }
                                await _context.SaveChangesAsync(); // All StoreProducts now have their generated IDs

                                // --- Initial PriceHistory row for each brand-new StoreProduct ---
                                // Only reached for products that were just created above (existing
                                // products never enter `keywordProducts` at all, since duplicates are
                                // filtered out earlier via `discoveredAsins`), so this can never insert
                                // a second history row for a product that already has one.
                                // Needs StoreProductId, which only exists after the SaveChangesAsync
                                // directly above generated it.
                                foreach (var (_, storeProduct) in keywordProducts)
                                {
                                    await _context.PriceHistories.AddAsync(new PriceHistory
                                    {
                                        StoreProductId = storeProduct.StoreProductId,
                                        Price = storeProduct.CurrentPrice,
                                        RecordedAt = DateTime.UtcNow
                                    });
                                }
                                await _context.SaveChangesAsync(); // Initial price history rows saved (also flushes the reactivated/updated products' PriceHistory rows added above)

                                await transaction.CommitAsync();
                                totalSaved += keywordProducts.Count;

                                if (keywordProducts.Count > 0)
                                {
                                    _logger.LogInformation(
                                        "Keyword '{keyword}': saved {count} new product(s) to the database, each with an initial PriceHistory row.",
                                        keyword, keywordProducts.Count);
                                }
                                if (keywordReactivatedCount > 0)
                                {
                                    _logger.LogInformation(
                                        "Keyword '{keyword}': reactivated {count} previously inactive product(s) - Amazon now shows a valid price for them again.",
                                        keyword, keywordReactivatedCount);
                                }
                                if (keywordDuplicatesUpdated > 0)
                                {
                                    _logger.LogInformation(
                                        "Keyword '{keyword}': refreshed {count} already-known product(s) for this store instead of re-creating them.",
                                        keyword, keywordDuplicatesUpdated);
                                }
                            }
                            catch
                            {
                                await transaction.RollbackAsync();
                                throw;
                            }
                        }
                        catch (Exception saveEx)
                        {
                            // One keyword's save failing must never abort the whole run - log it and
                            // move on to the next keyword. The products/reactivations/updates from this
                            // failed keyword are lost for this run, but every other keyword is unaffected.
                            _logger.LogError(saveEx,
                                "Failed to save {newCount} new product(s), {reactivatedCount} reactivated product(s), and/or {updatedCount} refreshed duplicate(s) discovered for keyword '{keyword}'. Continuing with the next keyword.",
                                keywordProducts.Count, keywordReactivatedCount, keywordDuplicatesUpdated, keyword);
                        }
                    }
                }

                stopwatch.Stop();

                _logger.LogInformation(
                    "Discovery Finished\n" +
                    "Keywords Searched: {keywords}\n" +
                    "Pages Crawled: {pages}\n" +
                    "Products Seen: {seen}\n" +
                    "Duplicate ASINs: {dup}\n" +
                    "Unique Products: {unique}\n" +
                    "Saved Products: {saved}\n" +
                    "Reactivated Products: {reactivated}\n" +
                    "Skipped (<{minPrice} SAR): {skippedPrice}\n" +
                    "Skipped (No ASIN): {skippedNoAsin}\n" +
                    "Skipped (Non-Split AC, new): {skippedNonSplitNew}\n" +
                    "Reactivations Blocked (Non-Split AC): {blockedReactivations}\n" +
                    "Execution Time: {time}",
                    keywordsSearched, pagesCrawled, productsSeen, duplicateAsins, uniqueProducts,
                    totalSaved, reactivatedProducts, _settings.MinimumPrice, skippedBelowMinPrice, skippedNoAsin,
                    skippedNonSplitNewProducts, blockedReactivationsNonSplit,
                    stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));

                _logger.LogInformation(
                    "Discovery Summary\n\n" +
                    "Basic Requests: {basic}\n" +
                    "Protected Requests: {protectedCount}\n" +
                    "Escalated Requests: {escalated}",
                    basicRequests, protectedRequests, escalatedRequests);

                // --- Credits estimate (based on the placeholder BasicCreditCost/ProtectedCreditCost
                // constants near the top of this class - tune those to your actual ZenRows plan for
                // an accurate number). Lets us decide, with real figures, whether to roll this
                // strategy out to all keywords. ---
                int totalRequests = basicRequests + protectedRequests;
                int estimatedCreditsUsed = (basicRequests * BasicCreditCost) + (protectedRequests * ProtectedCreditCost);
                int estimatedCreditsIfAllProtected = totalRequests * ProtectedCreditCost;
                int estimatedCreditsSaved = estimatedCreditsIfAllProtected - estimatedCreditsUsed;

                _logger.LogInformation(
                    "Credits Saved Estimate\n\n" +
                    "Basic Requests = {basic}\n" +
                    "Protected Requests = {protectedCount}\n" +
                    "Estimated Credits Used = {used}\n" +
                    "Estimated Credits if everything were Protected = {allProtected}\n" +
                    "Estimated Credits Saved = {saved}",
                    basicRequests, protectedRequests, estimatedCreditsUsed, estimatedCreditsIfAllProtected, estimatedCreditsSaved);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CRITICAL_ERROR during discovery.");
            }
        }

        // ======================================================================================
        // Basic -> Protected fallback (experiment)
        //
        // Rules:
        //   1) ALWAYS try Basic (premium_proxy=false) first.
        //   2) Escalate to Protected (premium_proxy=true) ONLY once, and ONLY when there is clear
        //      evidence Basic failed to retrieve the search page:
        //        - the HTTP request itself failed (network error / non-success status)
        //        - the response looks like a CAPTCHA / Robot Check page
        //        - the response could not be parsed as JSON
        //        - the response has no recognizable search-results structure at all
        //        - the response indicates Amazon blocked the request
        //   3) Never escalate just because the parsed item count is low/zero - that's treated as
        //      "ran out of pages for this keyword", not a failure of Basic mode.
        // ======================================================================================
        private async Task<DiscoveryFetchResult> FetchSearchPageWithFallbackAsync(string keyword, int page, string pageUrl)
        {
            string basicUrl = BuildZenRowsUrl(pageUrl, premiumProxy: false);

            // --- Attempt 1: Basic ---
            var basicResult = await GetWithRetryAsync(basicUrl);
            var classification = ClassifyResult(basicResult);

            if (!classification.HasIssue)
            {
                // Basic succeeded with strong-enough evidence of a valid search page - use it, don't
                // send a Protected request for this page.
                return new DiscoveryFetchResult
                {
                    Success = basicResult.Success,
                    Body = basicResult.Body,
                    StatusCode = basicResult.StatusCode,
                    FinalMode = "Basic",
                    Escalated = false
                };
            }

            // Only "hard" block evidence (CAPTCHA text, explicit 403, or a page that came back and
            // parsed but has no recognizable results structure) escalates straight away - that's
            // Amazon's response, not ours.
            //
            // Anything softer/ambiguous (thrown exceptions like TaskCanceledException/timeout/
            // connection reset, empty body, non-403/404 statuses, generic request failure) could
            // just as easily be OUR network having a bad moment - so we retry Basic ONE more time
            // before ever spending a Protected credit on it.
            if (!classification.IsHardBlockEvidence)
            {
                _logger.LogWarning(
                    "Keyword '{keyword}' page {page}: ambiguous Basic failure ({reason}). Retrying Basic once before considering Protected (could be our network, not Amazon).",
                    keyword, page, classification.Reason);

                var basicRetryResult = await GetWithRetryAsync(basicUrl);
                var retryClassification = ClassifyResult(basicRetryResult);

                if (!retryClassification.HasIssue)
                {
                    // The retry alone fixed it - it really was transient/our-side, not Amazon
                    // blocking us. No Protected request needed.
                    return new DiscoveryFetchResult
                    {
                        Success = basicRetryResult.Success,
                        Body = basicRetryResult.Body,
                        StatusCode = basicRetryResult.StatusCode,
                        FinalMode = "Basic",
                        Escalated = false
                    };
                }

                // Still failing after the extra Basic retry - now escalate, using whichever
                // classification is more specific.
                classification = retryClassification;
            }

            _logger.LogWarning(
                "Discovery Request:\nKeyword: {keyword}\nPage: {page}\nEscalating to Protected...\nReason: {reason}",
                keyword, page, classification.Reason);

            // --- Final attempt: Protected (only reached on strong/persistent evidence of failure) ---
            string protectedUrl = BuildZenRowsUrl(pageUrl, premiumProxy: true);
            var protectedResult = await GetWithRetryAsync(protectedUrl);

            return new DiscoveryFetchResult
            {
                Success = protectedResult.Success,
                Body = protectedResult.Body,
                StatusCode = protectedResult.StatusCode,
                FinalMode = "Protected",
                Escalated = true
            };
        }

        // Builds the ZenRows API URL for a given target page URL and proxy mode.
        // premiumProxy=false -> Basic mode. premiumProxy=true -> Protected mode.
        private string BuildZenRowsUrl(string targetUrl, bool premiumProxy)
        {
            string proxyFlag = premiumProxy ? "true" : "false";
            return $"https://api.zenrows.com/v1/?apikey={_apiKey}&url={Uri.EscapeDataString(targetUrl)}&autoparse=true&premium_proxy={proxyFlag}";
        }

        // Decides whether a ZenRows result gives strong enough evidence of failure to warrant a
        // Protected retry, and separates that evidence into two buckets:
        //
        //   - "Hard" evidence (IsHardBlockEvidence = true): Amazon itself is telling us something
        //     is wrong - a CAPTCHA/Robot Check page, an explicit 403 Forbidden, or a response that
        //     parsed fine as JSON but has none of the expected results structure at all. This is
        //     escalated to Protected immediately.
        //
        //   - "Soft"/ambiguous evidence (IsHardBlockEvidence = false): the kind of failure that
        //     could just as easily be OUR network (a thrown exception like TaskCanceledException/
        //     timeout/connection reset, an empty body, invalid/truncated JSON, a 429/5xx status).
        //     These get one extra Basic retry before Protected is ever considered, so a one-off
        //     network hiccup never costs a Protected credit.
        //
        // Returns HasIssue = false if Basic should be trusted as-is (even with zero/few items -
        // that alone is never treated as failure evidence).
        private ResultClassification ClassifyResult(ZenRowsCallResult result)
        {
            if (result.FailedDueToException)
            {
                return ResultClassification.Soft(
                    $"Request threw an exception ({result.ExceptionType}) - could be network, not necessarily Amazon.");
            }

            if (!result.Success)
            {
                if (result.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    return ResultClassification.Hard($"Request blocked by Amazon (status: {result.StatusCode}).");
                }

                return ResultClassification.Soft($"HTTP request failed (status: {result.StatusCode?.ToString() ?? "none"}).");
            }

            if (string.IsNullOrEmpty(result.Body))
            {
                return ResultClassification.Soft("Response body was empty.");
            }

            string lowerBody = result.Body.Length > 5000 ? result.Body.Substring(0, 5000).ToLowerInvariant() : result.Body.ToLowerInvariant();
            foreach (var indicator in CaptchaIndicators)
            {
                if (lowerBody.Contains(indicator))
                {
                    return ResultClassification.Hard("CAPTCHA / Robot Check page detected.");
                }
            }

            try
            {
                using var doc = JsonDocument.Parse(result.Body);
                var items = ExtractItemsArray(doc.RootElement);

                // Only flagged when the expected structure is entirely absent (no recognizable
                // results/products/items/data key AND root isn't itself an array). A recognized but
                // empty array is a legitimate "no more results for this keyword" case, not evidence
                // of a blocked/broken Basic request.
                if (items == null)
                {
                    return ResultClassification.Hard("Missing expected search page structure (no results/products/items/data array found).");
                }
            }
            catch (JsonException)
            {
                return ResultClassification.Soft("Search page could not be parsed (invalid/truncated JSON).");
            }

            return ResultClassification.Ok(); // Basic is trusted - no escalation.
        }

        private class ResultClassification
        {
            public bool HasIssue { get; private set; }
            public bool IsHardBlockEvidence { get; private set; }
            public string? Reason { get; private set; }

            public static ResultClassification Ok() => new ResultClassification { HasIssue = false };
            public static ResultClassification Hard(string reason) => new ResultClassification { HasIssue = true, IsHardBlockEvidence = true, Reason = reason };
            public static ResultClassification Soft(string reason) => new ResultClassification { HasIssue = true, IsHardBlockEvidence = false, Reason = reason };
        }

        private class DiscoveryFetchResult
        {
            public bool Success { get; set; }
            public string? Body { get; set; }
            public System.Net.HttpStatusCode? StatusCode { get; set; }
            public string FinalMode { get; set; } = "Basic";
            public bool Escalated { get; set; }
        }

        // Builds the Amazon search URL for a given keyword and page number.
        // Page 1 uses the plain search URL; page 2+ uses the localized path with an explicit
        // page parameter (not relying on Amazon's qid/xpid).
        private string BuildSearchPageUrl(string keyword, int page)
        {
            string encodedKeyword = Uri.EscapeDataString(keyword).Replace("%20", "+");

            if (page <= 1)
                return $"https://www.amazon.sa/s?k={encodedKeyword}";

            return $"https://www.amazon.sa/-/en/s?k={encodedKeyword}&page={page}";
        }

        // Retries a ZenRows call up to 3 times with exponential backoff (2s, 4s, 8s) on transient
        // failures (network errors, timeouts, 429/5xx). Does not retry on non-transient client
        // errors (e.g. 4xx other than 429). Shared by both Basic and Protected attempts.
        //
        // Also reports whether the FINAL failure (if any) came from a thrown exception
        // (TaskCanceledException/timeout/connection reset/etc.) rather than a clean HTTP response.
        // That distinction matters to the fallback logic: an exception can just as easily mean
        // "our network had a hiccup" as "Amazon blocked us", so it gets treated more cautiously
        // (retry Basic once more) instead of immediately burning a Protected credit.
        private async Task<ZenRowsCallResult> GetWithRetryAsync(string url, int maxAttempts = 3)
        {
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    var response = await _httpClient.GetAsync(url);
                    var body = await response.Content.ReadAsStringAsync();

                    if (response.IsSuccessStatusCode)
                        return new ZenRowsCallResult { Success = true, Body = body, StatusCode = response.StatusCode };

                    bool isTransient = response.StatusCode == System.Net.HttpStatusCode.TooManyRequests
                        || (int)response.StatusCode >= 500;

                    if (!isTransient || attempt == maxAttempts)
                        return new ZenRowsCallResult { Success = false, Body = body, StatusCode = response.StatusCode };

                    _logger.LogWarning("ZenRows request failed with {status} on attempt {attempt}/{max}. Retrying...", response.StatusCode, attempt, maxAttempts);
                }
                catch (Exception ex) when (attempt < maxAttempts)
                {
                    _logger.LogWarning(ex, "ZenRows request threw an exception on attempt {attempt}/{max}. Retrying...", attempt, maxAttempts);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "ZenRows request failed after {max} attempts.", maxAttempts);
                    return new ZenRowsCallResult
                    {
                        Success = false,
                        Body = null,
                        StatusCode = null,
                        FailedDueToException = true,
                        ExceptionType = ex.GetType().Name
                    };
                }

                int delaySeconds = (int)Math.Pow(2, attempt); // 2s, 4s, 8s
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
            }

            return new ZenRowsCallResult { Success = false, Body = null, StatusCode = null };
        }

        private class ZenRowsCallResult
        {
            public bool Success { get; set; }
            public string? Body { get; set; }
            public System.Net.HttpStatusCode? StatusCode { get; set; }
            public bool FailedDueToException { get; set; }
            public string? ExceptionType { get; set; }
        }

        // Looks for the items array under a few common key names, or at the root itself if it's already an array
        private List<JsonElement>? ExtractItemsArray(JsonElement root)
        {
            if (root.ValueKind == JsonValueKind.Array)
                return root.EnumerateArray().ToList();

            foreach (var key in new[] { "results", "products", "items", "data" })
            {
                if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    return arr.EnumerateArray().ToList();
            }
            return null;
        }

        private string? GetStringFlexible(JsonElement item, params string[] possibleKeys)
        {
            foreach (var key in possibleKeys)
            {
                if (item.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String)
                    return val.GetString();
            }
            return null;
        }

        private decimal GetPriceFlexible(JsonElement item)
        {
            foreach (var key in new[] { "price", "current_price", "price_value" })
            {
                if (item.TryGetProperty(key, out var val))
                {
                    if (val.ValueKind == JsonValueKind.Number && val.TryGetDecimal(out var num))
                        return num;

                    if (val.ValueKind == JsonValueKind.String)
                    {
                        var digitsOnly = new string(val.GetString()!.Where(c => char.IsDigit(c) || c == '.').ToArray());
                        if (decimal.TryParse(digitsOnly, out var parsed))
                            return parsed;
                    }
                }
            }
            return 0;
        }

        private string ExtractAsinFromUrl(string? url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            var match = System.Text.RegularExpressions.Regex.Match(url, @"/(dp|gp/product)/([A-Z0-9]{10})");
            return match.Success ? match.Groups[2].Value : "";
        }

        private string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "...";

        public async Task UpdateProductDetailsAsync(int id, string url) => await Task.CompletedTask;
        public async Task UpdateProductPriceAsync(int id, string url) => await Task.CompletedTask;
    }
}