using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;
using Masloohak.Infrastructure.Scraping.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Masloohak.Infrastructure.Scraping.Saco
{
    // ==================================================================================
    // SacoDiscoveryService
    //
    // Same architecture as NoonDiscoveryService: resolves Category/Store once (cached
    // statics), runs the crawl, batches Product/StoreProduct/PriceHistory saves per page
    // instead of per item, tracks duplicate detection + reactivation, and logs a final
    // statistics summary. The only real difference from Noon is the source: Saco is not
    // scraped via ZenRows/HtmlAgilityPack - it is queried directly against Saco's public
    // Algolia index, exactly as the original SacoScraperService did. That request/parsing
    // logic (payload shape, field extraction, ExtractModelNumber, FormatFeatureEn) is
    // reused unchanged.
    //
    // NOTE (Specs -> Feature migration): Product.Specs has been removed from the schema.
    // The English feature/spec string built from Saco's Algolia data (name_en + brand)
    // now populates Product.FeatureEn. Saco has no reliable Arabic feature source (only
    // name_ar exists, which is used for ProductNameAr), so Product.FeatureAr is
    // intentionally left untouched here rather than guessed/translated.
    // ==================================================================================
    public class SacoDiscoveryService : IScraperService
    {
        private const int FallbackCategoryId = 5;
        private const string CategoryNameToMatch = "Air Conditioners"; // TODO: confirm this matches Category.Name in your DB
        private const string StoreNameToMatch = "Saco"; // TODO: confirm this matches Store.StoreName in your DB

        private const string AlgoliaUrl = "https://4av7dl704c-dsn.algolia.net/1/indexes/*/queries?x-algolia-agent=Algolia%20for%20JavaScript%20(5.49.0)%3B%20Lite%20(5.49.0)%3B%20Browser&x-algolia-api-key=52ffe9e275f3cadedbc618d605d56071&x-algolia-application-id=4AV7DL704C";
        private const string SacoBaseUrl = "https://www.saco.sa";

        // Cached across calls within the app's lifetime, same reasoning as Noon: avoid
        // hitting the DB on every job run. Separate static fields from Noon's/Amazon's
        // (different class = different statics), so the services never collide.
        private static int? _cachedCategoryId;
        private static int? _cachedStoreId;
        private static readonly SemaphoreSlim _cacheLock = new SemaphoreSlim(1, 1);

        private const int MaxPages = 20;
        private const int HitsPerPage = 24;
        private const string AlgoliaQuery = "Split Air Conditioners";
        private const string AlgoliaIndexName = "saco_eu_prod_en_products";

        private readonly MasloohakDbContext _context;
        private readonly ILogger<SacoDiscoveryService> _logger;
        private readonly HttpClient _httpClient;
        private readonly SacoDiscoverySettings _settings;

        public SacoDiscoveryService(
            MasloohakDbContext context,
            ILogger<SacoDiscoveryService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;
            // Named "Saco" HttpClient - configured (base config/timeout) in Program.cs,
            // same pattern as Noon's shared "ZenRows" client.
            _httpClient = httpClientFactory.CreateClient("Saco");

            _settings = configuration.GetSection("SacoDiscovery").Get<SacoDiscoverySettings>() ?? new SacoDiscoverySettings();
        }

        // Resolves the "Air Conditioners" CategoryId once and caches it. Falls back to
        // FallbackCategoryId if the category can't be found, so the job never hard-fails on this.
        private async Task<int> GetCategoryIdAsync()
        {
            if (_cachedCategoryId.HasValue) return _cachedCategoryId.Value;

            await _cacheLock.WaitAsync();
            try
            {
                if (_cachedCategoryId.HasValue) return _cachedCategoryId.Value;

                var category = await _context.Categories
                    .Where(c => c.Name.ToLower().Contains("conditioner"))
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

        // Resolves the "Saco" StoreId once and caches it. Falls back to 1 if not found -
        // in practice you'll want a real "Saco" row in the Stores table before running this.
        private async Task<int> GetStoreIdAsync()
        {
            if (_cachedStoreId.HasValue) return _cachedStoreId.Value;

            await _cacheLock.WaitAsync();
            try
            {
                if (_cachedStoreId.HasValue) return _cachedStoreId.Value;

                var store = await _context.Stores
                    .Where(s => s.StoreName.ToLower().Contains("saco"))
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

            int pagesCrawled = 0;
            int productsSeen = 0;
            int skippedNotSplitAc = 0;
            int skippedNoModelOrPrice = 0;
            int duplicateModelsThisRun = 0;
            int uniqueProducts = 0;
            int newProducts = 0;
            int updatedProducts = 0;
            int reactivatedProducts = 0;
            int totalSaved = 0;
            int requestsMade = 0;
            int failedRequests = 0;

            try
            {
                _logger.LogInformation(
                    "Saco Discovery Started. MaxPages: {maxPages}, HitsPerPage: {hitsPerPage}",
                    MaxPages, HitsPerPage);

                int categoryId = await GetCategoryIdAsync();
                int storeId = await GetStoreIdAsync();

                // Same reasoning as Noon: deactivate everything up front, then reactivate as
                // hits come back in from the crawl. Anything left inactive at the end of the
                // run genuinely disappeared from Saco's catalog/search results.
                var existingStoreProducts = await _context.StoreProducts
                    .Where(sp => sp.StoreId == storeId)
                    .ToListAsync();
                foreach (var sp in existingStoreProducts) { sp.IsActive = false; }
                await _context.SaveChangesAsync();

                var storeProductsByProductId = existingStoreProducts.ToDictionary(sp => sp.ProductId, sp => sp);

                // Duplicate detection within this run - same shape as Noon's discoveredCodes
                // HashSet, keyed by ModelNumber since Saco has no ASIN/product-code equivalent.
                var discoveredModelNumbers = new HashSet<string>();

                for (int page = 0; page < MaxPages; page++)
                {
                    var payloadObject = new
                    {
                        requests = new[]
                        {
                            new { indexName = AlgoliaIndexName, query = AlgoliaQuery, page = page, hitsPerPage = HitsPerPage }
                        }
                    };
                    string jsonPayload = JsonSerializer.Serialize(payloadObject);
                    var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

                    requestsMade++;
                    HttpResponseMessage response;
                    try
                    {
                        response = await _httpClient.PostAsync(AlgoliaUrl, content);
                    }
                    catch (Exception ex)
                    {
                        failedRequests++;
                        _logger.LogWarning(ex, "Saco Discovery: request failed on page {page}. Stopping crawl.", page);
                        break;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        failedRequests++;
                        _logger.LogWarning("Saco Discovery: page {page} returned status {status}. Stopping crawl.", page, response.StatusCode);
                        break;
                    }

                    string jsonResponse = await response.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(jsonResponse);
                    var hits = doc.RootElement.GetProperty("results")[0].GetProperty("hits");
                    if (hits.GetArrayLength() == 0)
                    {
                        _logger.LogInformation("Saco Discovery: page {page} returned no hits. Ending crawl.", page);
                        break;
                    }

                    pagesCrawled++;

                    var pageProductsToAdd = new List<Product>();
                    var pageStoreProductsPending = new List<(Product product, StoreProduct storeProduct, bool isNew)>();

                    foreach (var hit in hits.EnumerateArray())
                    {
                        productsSeen++;

                        string nameEn = hit.TryGetProperty("name_en", out var nEn) ? nEn.GetString() : (hit.TryGetProperty("name", out var n) ? n.GetString() : "");
                        string nameAr = hit.TryGetProperty("name_ar", out var nAr) ? nAr.GetString() : "";

                        bool isSplitAC = nameEn.Contains("Split", StringComparison.OrdinalIgnoreCase);
                        if (!isSplitAC)
                        {
                            skippedNotSplitAc++;
                            continue;
                        }

                        string brand = hit.TryGetProperty("brand_label", out var b) && !string.IsNullOrEmpty(b.GetString()) ? b.GetString() : nameEn.Split(' ')[0];
                        string modelNumber = ExtractModelNumber(nameEn);
                        // English feature/spec string, built from the English name + brand.
                        // Saco has no Arabic equivalent source, so there is no featureAr here.
                        string featureEn = FormatFeatureEn(nameEn, brand);

                        decimal currentPrice = 0;
                        if (hit.TryGetProperty("price", out var pObj))
                        {
                            if (pObj.TryGetProperty("group_0", out var g) && g.TryGetProperty("final_price", out var fp))
                                currentPrice = fp.GetDecimal();
                            else if (pObj.TryGetProperty("default", out var def))
                                currentPrice = def.GetDecimal();
                            else if (pObj.ValueKind == JsonValueKind.Number)
                                currentPrice = pObj.GetDecimal();
                        }

                        string imageUrl = hit.TryGetProperty("_media_", out var m) && m.TryGetProperty("image", out var i) && i.GetArrayLength() > 0 ? i[0].GetProperty("image").GetString() : "";
                        string urlKey = hit.TryGetProperty("url_key", out var u) ? u.GetString() : "";

                        if (modelNumber == "UNKNOWN" || currentPrice == 0)
                        {
                            skippedNoModelOrPrice++;
                            continue;
                        }

                        if (!discoveredModelNumbers.Add(modelNumber))
                        {
                            duplicateModelsThisRun++;
                        }
                        else
                        {
                            uniqueProducts++;
                        }

                        var dbProduct = await _context.Products.FirstOrDefaultAsync(p => p.ModelNumber == modelNumber);
                        bool isNewProduct = dbProduct == null;

                        if (isNewProduct)
                        {
                            dbProduct = new Product
                            {
                                ProductNameAr = nameAr,
                                ProductNameEn = nameEn,
                                ModelNumber = modelNumber,
                                CategoryId = categoryId,
                                Brand = brand,
                                FeatureEn = featureEn,
                                // FeatureAr intentionally left unset: no reliable Arabic
                                // feature source exists in the Saco integration.
                                CreatedAt = DateTime.UtcNow
                            };
                            pageProductsToAdd.Add(dbProduct);
                            newProducts++;
                        }
                        else
                        {
                            dbProduct.ProductNameAr = nameAr;
                            dbProduct.ProductNameEn = nameEn;
                            dbProduct.Brand = brand;
                            dbProduct.FeatureEn = featureEn;
                            // FeatureAr intentionally left untouched here for the same reason.
                            updatedProducts++;
                        }

                        StoreProduct storeProduct = null;
                        bool isNewStoreProduct = false;

                        if (!isNewProduct && storeProductsByProductId.TryGetValue(dbProduct.ProductId, out var existingSp))
                        {
                            bool wasInactive = !existingSp.IsActive;
                            existingSp.CurrentPrice = currentPrice;
                            existingSp.ImageUrl = imageUrl;
                            existingSp.IsActive = true;
                            existingSp.LastUpdatedAt = DateTime.UtcNow;
                            existingSp.LastPriceCheck = DateTime.UtcNow;
                            storeProduct = existingSp;

                            if (wasInactive) reactivatedProducts++;
                        }
                        else
                        {
                            storeProduct = new StoreProduct
                            {
                                StoreId = storeId,
                                CurrentPrice = currentPrice,
                                OriginalUrl = $"{SacoBaseUrl}/en/product/{urlKey}",
                                ImageUrl = imageUrl,
                                IsActive = true,
                                IsDetailsFetched = true,
                                LastUpdatedAt = DateTime.UtcNow,
                                LastPriceCheck = DateTime.UtcNow
                            };
                            isNewStoreProduct = true;
                        }

                        pageStoreProductsPending.Add((dbProduct, storeProduct, isNewStoreProduct));
                    }

                    // Batched save for this page - same three-phase shape as Noon
                    // (Products first so IDs are generated, then StoreProducts, then
                    // PriceHistory), instead of a SaveChangesAsync per item.
                    if (pageProductsToAdd.Count > 0 || pageStoreProductsPending.Count > 0)
                    {
                        try
                        {
                            using var transaction = await _context.Database.BeginTransactionAsync();
                            try
                            {
                                foreach (var p in pageProductsToAdd)
                                    await _context.Products.AddAsync(p);
                                await _context.SaveChangesAsync();

                                foreach (var (product, storeProduct, isNew) in pageStoreProductsPending)
                                {
                                    if (isNew)
                                    {
                                        storeProduct.ProductId = product.ProductId;
                                        await _context.StoreProducts.AddAsync(storeProduct);
                                    }
                                }
                                await _context.SaveChangesAsync();

                                foreach (var (_, storeProduct, _) in pageStoreProductsPending)
                                {
                                    await _context.PriceHistories.AddAsync(new PriceHistory
                                    {
                                        StoreProductId = storeProduct.StoreProductId,
                                        Price = storeProduct.CurrentPrice,
                                        RecordedAt = DateTime.UtcNow
                                    });
                                }
                                await _context.SaveChangesAsync();

                                await transaction.CommitAsync();

                                totalSaved += pageStoreProductsPending.Count;

                                foreach (var (product, storeProduct, isNew) in pageStoreProductsPending)
                                {
                                    if (isNew) storeProductsByProductId[product.ProductId] = storeProduct;
                                }

                                _logger.LogInformation(
                                    "Saco Discovery: page {page} - saved {count} product(s) with PriceHistory rows.",
                                    page, pageStoreProductsPending.Count);
                            }
                            catch
                            {
                                await transaction.RollbackAsync();
                                throw;
                            }
                        }
                        catch (Exception saveEx)
                        {
                            _logger.LogError(saveEx,
                                "Saco Discovery: failed to save page {page}'s batch ({count} product(s)). Continuing with the next page.",
                                page, pageStoreProductsPending.Count);
                        }
                    }

                    await Task.Delay(2000);
                }

                stopwatch.Stop();

                _logger.LogInformation(
                    "Saco Discovery Finished\n" +
                    "Pages Crawled: {pages}\n" +
                    "Requests Made: {requests}\n" +
                    "Failed Requests: {failedRequests}\n" +
                    "Products Seen: {seen}\n" +
                    "Skipped (Not Split AC): {skippedNotSplit}\n" +
                    "Skipped (No Model/Price): {skippedNoModel}\n" +
                    "Duplicate Models This Run: {dup}\n" +
                    "Unique Products: {unique}\n" +
                    "New Products: {newP}\n" +
                    "Updated Products: {updP}\n" +
                    "Reactivated Products: {reactivated}\n" +
                    "Saved Store Products: {saved}\n" +
                    "Execution Time: {time}",
                    pagesCrawled, requestsMade, failedRequests, productsSeen, skippedNotSplitAc, skippedNoModelOrPrice,
                    duplicateModelsThisRun, uniqueProducts, newProducts, updatedProducts, reactivatedProducts, totalSaved,
                    stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CRITICAL_ERROR during Saco discovery.");
            }
        }

        private string ExtractModelNumber(string input)
        {
            if (string.IsNullOrEmpty(input)) return "UNKNOWN";
            var matches = Regex.Matches(input, @"[A-Z0-9-/]{5,}");
            return matches.Count > 0 ? matches[matches.Count - 1].Value.ToUpper() : "UNKNOWN";
        }

        // Renamed from FormatSpecs -> FormatFeatureEn as part of the Specs -> Feature
        // migration. Logic is unchanged: still builds an English-only string from the
        // English name + brand (Saco has no Arabic source for this data).
        private string FormatFeatureEn(string name, string brand)
        {
            var stopWords = new[] { "And", "The", "White", "Inverter", "Series", "T4" };
            var words = name.Replace("-", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var filteredWords = new List<string> { brand };

            foreach (var word in words)
            {
                if (stopWords.Contains(word, StringComparer.OrdinalIgnoreCase)) continue;
                string cleanedWord = word;
                if (word.Equals("Cool", StringComparison.OrdinalIgnoreCase) || word.Equals("Cooling", StringComparison.OrdinalIgnoreCase)) cleanedWord = "Cold";
                else if (word.Equals("Heating", StringComparison.OrdinalIgnoreCase)) cleanedWord = "Hot";
                filteredWords.Add(cleanedWord);
            }
            return string.Join(" - ", filteredWords.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        public async Task UpdateProductDetailsAsync(int storeProductId, string url) => await Task.CompletedTask;
        public async Task UpdateProductPriceAsync(int storeProductId, string url) => await Task.CompletedTask;
    }

    public class SacoDiscoverySettings
    {
        public int MaxPages { get; set; } = 20;
        public int HitsPerPage { get; set; } = 24;
    }
}