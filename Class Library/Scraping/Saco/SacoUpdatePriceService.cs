using Masloohak.Core.Entities;
using Masloohak.Infrastructure.Data;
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
using System.Threading.Tasks;

namespace Masloohak.Infrastructure.Scraping.Saco
{
    /// <summary>
    /// Completes price refreshes for Saco StoreProducts that Discovery already inserted.
    /// Same responsibility split as Noon's Update service: SacoDiscoveryService only
    /// discovers/creates products; this service ONLY refreshes price fields on existing
    /// rows. Never touches Product data (name/brand/specs/model), never creates new
    /// Products or StoreProducts.
    ///
    /// Source: same Algolia index Discovery uses (Saco has no per-product detail-page
    /// fetch like Noon/Amazon - price is already present in the search-hit payload), so
    /// this service re-walks the same paginated Algolia query, builds a
    /// ModelNumber -> price lookup, then batches through Saco's active StoreProducts and
    /// updates:
    ///   - CurrentPrice
    ///   - LastPriceCheck
    ///   - LastUpdatedAt
    ///   - PriceHistory (new row per updated product)
    /// </summary>
    public class SacoUpdatePriceService
    {
        private const string AlgoliaUrl = "https://4av7dl704c-dsn.algolia.net/1/indexes/*/queries?x-algolia-agent=Algolia%20for%20JavaScript%20(5.49.0)%3B%20Lite%20(5.49.0)%3B%20Browser&x-algolia-api-key=52ffe9e275f3cadedbc618d605d56071&x-algolia-application-id=4AV7DL704C";

        private const int MaxPages = 20;
        private const int HitsPerPage = 24;
        private const string AlgoliaQuery = "Split Air Conditioners";
        private const string AlgoliaIndexName = "saco_eu_prod_en_products";
        private const string StoreNameToMatch = "Saco"; // TODO: confirm this matches Store.StoreName in your DB

        private readonly MasloohakDbContext _context;
        private readonly ILogger<SacoUpdatePriceService> _logger;
        private readonly HttpClient _httpClient;
        private readonly SacoUpdatePriceSettings _settings;

        public SacoUpdatePriceService(
            MasloohakDbContext context,
            ILogger<SacoUpdatePriceService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;
            _httpClient = httpClientFactory.CreateClient("Saco"); // same named client Discovery uses
            _settings = configuration.GetSection("SacoUpdatePrice").Get<SacoUpdatePriceSettings>() ?? new SacoUpdatePriceSettings();
        }

        private async Task<int> GetStoreIdAsync()
        {
            var store = await _context.Stores
                .Where(s => s.StoreName.ToLower().Contains("saco"))
                .Select(s => new { s.StoreId })
                .FirstOrDefaultAsync();

            if (store == null)
            {
                _logger.LogWarning("Store '{name}' not found in DB. Falling back to StoreId=1.", StoreNameToMatch);
                return 4;
            }
            return store.StoreId;
        }

        // ---------------------------------------------------------------------
        // Entry point. Pulls current prices from Algolia (same pagination/parsing shape
        // as Discovery), then batches through Saco's active StoreProducts and updates
        // ONLY price-related fields. Same batching/logging/statistics shape as Noon.
        // ---------------------------------------------------------------------
        public async Task UpdateProductPricesAsync()
        {
            var stopwatch = Stopwatch.StartNew();

            int pagesCrawled = 0;
            int requestsMade = 0;
            int failedRequests = 0;
            int hitsSeen = 0;

            try
            {
                _logger.LogInformation("Saco UpdatePrice Started. MaxPages: {maxPages}, HitsPerPage: {hitsPerPage}", MaxPages, HitsPerPage);

                int storeId = await GetStoreIdAsync();

                // Build a ModelNumber -> price lookup from Algolia, same parsing rules
                // Discovery uses (isSplitAC filter, ExtractModelNumber, price extraction).
                var priceByModelNumber = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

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
                        _logger.LogWarning(ex, "Saco UpdatePrice: request failed on page {page}. Stopping crawl.", page);
                        break;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        failedRequests++;
                        _logger.LogWarning("Saco UpdatePrice: page {page} returned status {status}. Stopping crawl.", page, response.StatusCode);
                        break;
                    }

                    string jsonResponse = await response.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(jsonResponse);
                    var hits = doc.RootElement.GetProperty("results")[0].GetProperty("hits");
                    if (hits.GetArrayLength() == 0)
                    {
                        _logger.LogInformation("Saco UpdatePrice: page {page} returned no hits. Ending crawl.", page);
                        break;
                    }

                    pagesCrawled++;

                    foreach (var hit in hits.EnumerateArray())
                    {
                        hitsSeen++;

                        string nameEn = hit.TryGetProperty("name_en", out var nEn) ? nEn.GetString() : (hit.TryGetProperty("name", out var n) ? n.GetString() : "");
                        bool isSplitAC = nameEn.Contains("Split", StringComparison.OrdinalIgnoreCase);
                        if (!isSplitAC) continue;

                        string modelNumber = ExtractModelNumber(nameEn);
                        if (modelNumber == "UNKNOWN") continue;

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

                        if (currentPrice == 0) continue;

                        priceByModelNumber[modelNumber] = currentPrice;
                    }

                    await Task.Delay(2000);
                }

                // ---------------------------------------------------------------------
                // Batch through existing Saco StoreProducts and apply price-only updates.
                // Same batching shape as Noon (BatchSize from config, loop until none left).
                // ---------------------------------------------------------------------
                int totalUpdated = 0, totalSkippedNoMatch = 0, batchNumber = 0;

                while (true)
                {
                    var batch = await _context.StoreProducts
                        .Include(sp => sp.Product)
                        .Where(sp => sp.StoreId == storeId && sp.IsActive)
                        .OrderBy(sp => sp.StoreProductId)
                        .Skip(batchNumber * _settings.BatchSize)
                        .Take(_settings.BatchSize)
                        .ToListAsync();

                    if (batch.Count == 0)
                        break;

                    batchNumber++;
                    _logger.LogInformation("Saco UpdatePrice: batch #{batchNumber} - {count} StoreProduct(s).", batchNumber, batch.Count);

                    var priceHistoriesToAdd = new List<PriceHistory>();

                    foreach (var storeProduct in batch)
                    {
                        string modelNumber = storeProduct.Product?.ModelNumber;

                        if (string.IsNullOrEmpty(modelNumber) || !priceByModelNumber.TryGetValue(modelNumber, out var newPrice))
                        {
                            totalSkippedNoMatch++;
                            continue;
                        }

                        // Price-only mutation - Product data is never touched here.
                        storeProduct.CurrentPrice = newPrice;
                        storeProduct.LastPriceCheck = DateTime.UtcNow;
                        storeProduct.LastUpdatedAt = DateTime.UtcNow;

                        priceHistoriesToAdd.Add(new PriceHistory
                        {
                            StoreProductId = storeProduct.StoreProductId,
                            Price = newPrice,
                            RecordedAt = DateTime.UtcNow
                        });

                        totalUpdated++;
                    }

                    // Batched save - one SaveChangesAsync for the whole batch's price
                    // updates, plus one for the PriceHistory inserts, not per item.
                    await _context.SaveChangesAsync();

                    if (priceHistoriesToAdd.Count > 0)
                    {
                        await _context.PriceHistories.AddRangeAsync(priceHistoriesToAdd);
                        await _context.SaveChangesAsync();
                    }

                    _logger.LogInformation(
                        "Saco UpdatePrice: batch #{batchNumber} - updated {updated} StoreProduct(s), {history} PriceHistory row(s) inserted.",
                        batchNumber, priceHistoriesToAdd.Count, priceHistoriesToAdd.Count);
                }

                stopwatch.Stop();

                _logger.LogInformation(
                    "Saco UpdatePrice Finished\n" +
                    "Pages Crawled: {pages}\n" +
                    "Requests Made: {requests}\n" +
                    "Failed Requests: {failedRequests}\n" +
                    "Hits Seen: {hitsSeen}\n" +
                    "Models Priced (Algolia): {priced}\n" +
                    "StoreProducts Updated: {updated}\n" +
                    "StoreProducts Skipped (No Price Match): {skipped}\n" +
                    "Execution Time: {time}",
                    pagesCrawled, requestsMade, failedRequests, hitsSeen, priceByModelNumber.Count,
                    totalUpdated, totalSkippedNoMatch, stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CRITICAL_ERROR during Saco price update.");
            }
        }

        private string ExtractModelNumber(string input)
        {
            if (string.IsNullOrEmpty(input)) return "UNKNOWN";
            var matches = System.Text.RegularExpressions.Regex.Matches(input, @"[A-Z0-9-/]{5,}");
            return matches.Count > 0 ? matches[matches.Count - 1].Value.ToUpper() : "UNKNOWN";
        }
    }

    public class SacoUpdatePriceSettings
    {
        public int BatchSize { get; set; } = 50;
    }
}