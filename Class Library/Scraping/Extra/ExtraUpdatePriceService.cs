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
using System.Text.Json;
using System.Threading.Tasks;

namespace Masloohak.Infrastructure.Scraping.Extra
{
    // Bound from the "ExtraPrice" section of appsettings.json (add it if missing).
    public class ExtraPriceSettings
    {
        public int BatchSize { get; set; } = 50;

        // Same Unbxd category-search API ExtraDiscoveryService uses. Kept as its own setting here
        // (rather than sharing ExtraDiscoverySettings) so this service can be configured/pointed
        // independently if needed.
        public string BaseApiUrl { get; set; } =
            "https://search.unbxd.io/8fb45132f31d81ab46966cc135c24430/ss-unbxd-auk-extra-saudi-ar-prod11541714990564/search?stats=price&selectedfacet=true&facet.multiselect=true&rows=24&q=Split+Air+Conditioners&filter=type%3APRODUCT&version=V2";
        public int MaxPages { get; set; } = 20;
        public int DelayMsBetweenPages { get; set; } = 2000;
    }

    /// <summary>
    /// Refreshes CurrentPrice for existing active Extra StoreProducts and appends a PriceHistory
    /// row whenever the price actually changes. Never inserts new Products/StoreProducts, never
    /// deletes rows, and never touches the Products table - it only updates CurrentPrice,
    /// LastPriceCheck and LastUpdatedAt on existing StoreProduct rows (plus PriceHistory when the
    /// price moved). Does not touch ExtraDiscoveryService's job in any way.
    ///
    /// NOTE: This version checks ALL active StoreProducts every run (no 7-day "due for check"
    /// filter) - same behavior as SacoUpdatePriceService - batching through them via
    /// Skip/Take until none remain, instead of pulling a single bounded batch.
    ///
    /// IMPORTANT (why this doesn't scrape individual product pages like AmazonPriceService does):
    /// Extra's product page renders its price client-side via JavaScript after the initial page
    /// load - the raw HTML returned by a plain HTTP GET never contains the price at all, so no
    /// HtmlAgilityPack selector could ever find it there. Extra's category-search API (Unbxd) -
    /// the same one ExtraDiscoveryService already uses successfully - DOES return prices directly
    /// in its JSON response. So instead of fetching each product's own page, this service re-fetches
    /// that same bulk category listing and matches the current price back to each StoreProduct by
    /// its Product's ModelNumber.
    /// </summary>
    public class ExtraUpdatePriceService
    {
        // Extra's StoreId in the Stores table.
        // TODO: change this if Extra's actual StoreId differs in your database - kept as a single
        // constant here so it's easy to update in one place.
        private const int ExtraStoreId = 3;

        private readonly MasloohakDbContext _context;
        private readonly ILogger<ExtraUpdatePriceService> _logger;
        private readonly HttpClient _httpClient;
        private readonly ExtraPriceSettings _settings;

        public ExtraUpdatePriceService(
            MasloohakDbContext context,
            ILogger<ExtraUpdatePriceService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;
            _httpClient = httpClientFactory.CreateClient("Extra"); // same named client ExtraDiscoveryService uses
            if (_httpClient.Timeout == default)
                _httpClient.Timeout = TimeSpan.FromMinutes(2);
            if (!_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
            {
                _httpClient.DefaultRequestHeaders.Add("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
            }

            _settings = configuration.GetSection("ExtraPrice").Get<ExtraPriceSettings>() ?? new ExtraPriceSettings();
            if (string.IsNullOrWhiteSpace(_settings.BaseApiUrl))
            {
                _logger.LogWarning("ExtraPrice:BaseApiUrl is missing or empty in configuration. Falling back to the built-in default URL.");
                _settings.BaseApiUrl = new ExtraPriceSettings().BaseApiUrl;
            }
        }

        public async Task UpdateProductPriceAsync()
        {
            var stopwatch = Stopwatch.StartNew();

            try
            {
                // Fetch the current catalog once (same Unbxd category-search API Discovery uses)
                // and build a ModelNumber -> current price lookup from it.
                var currentPricesByModelNumber = await FetchCurrentPricesFromUnbxdAsync();

                if (currentPricesByModelNumber.Count == 0)
                {
                    _logger.LogWarning("ExtraPrice: Unbxd catalog fetch returned no products at all - aborting this run without touching any StoreProduct.");
                    return;
                }

                int updated = 0, unchanged = 0, notFoundInCatalog = 0, failed = 0, totalProcessed = 0;
                int batchNumber = 0;

                // ---------------------------------------------------------------------
                // Batch through ALL active Extra StoreProducts (no LastPriceCheck filter),
                // same Skip/Take-until-empty shape as SacoUpdatePriceService.
                // ---------------------------------------------------------------------
                while (true)
                {
                    var batch = await (
                        from sp in _context.StoreProducts
                        join pr in _context.Products on sp.ProductId equals pr.ProductId
                        where sp.StoreId == ExtraStoreId && sp.IsActive
                        orderby sp.StoreProductId
                        select new { StoreProduct = sp, pr.ModelNumber }
                    )
                    .Skip(batchNumber * _settings.BatchSize)
                    .Take(_settings.BatchSize)
                    .ToListAsync();

                    if (batch.Count == 0)
                        break;

                    batchNumber++;
                    _logger.LogInformation("ExtraPrice: batch #{batchNumber} - {count} active StoreProduct(s).", batchNumber, batch.Count);

                    int unsavedCount = 0;
                    const int SaveEveryNProducts = 20;

                    for (int i = 0; i < batch.Count; i++)
                    {
                        var entry = batch[i];
                        var storeProduct = entry.StoreProduct;

                        try
                        {
                            var outcome = ProcessOne(storeProduct, entry.ModelNumber, currentPricesByModelNumber);
                            switch (outcome)
                            {
                                case PriceCheckOutcome.Updated: updated++; break;
                                case PriceCheckOutcome.Unchanged: unchanged++; break;
                                case PriceCheckOutcome.NotFoundInCatalog: notFoundInCatalog++; break;
                            }
                            unsavedCount++;
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            _logger.LogWarning(ex,
                                "Product {storeProductId} | ModelNumber={modelNumber} | Price check FAILED\nReason: {reason}",
                                storeProduct.StoreProductId, entry.ModelNumber, ex.Message);
                        }

                        totalProcessed++;

                        bool isLastInBatch = i == batch.Count - 1;

                        if (unsavedCount >= SaveEveryNProducts || (isLastInBatch && unsavedCount > 0))
                        {
                            try
                            {
                                await _context.SaveChangesAsync();
                                _context.ChangeTracker.Clear();
                                unsavedCount = 0;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "Failed saving batch #{batchNumber}.", batchNumber);
                                throw;
                            }
                        }
                    }

                    _logger.LogInformation("ExtraPrice: batch #{batchNumber} finished.", batchNumber);
                }

                stopwatch.Stop();
                _logger.LogInformation(
                    "ExtraPrice run finished.\n" +
                    "Updated Prices: {updated}\n" +
                    "Unchanged Prices: {unchanged}\n" +
                    "Not Found In Catalog: {notFound}\n" +
                    "Failed: {failed}\n" +
                    "Total Processed: {total}\n" +
                    "Execution Time: {time}",
                    updated, unchanged, notFoundInCatalog, failed, totalProcessed, stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "ExtraPrice run stopped. Critical Error: {message}", ex.Message);
            }
        }

        private enum PriceCheckOutcome { Updated, Unchanged, NotFoundInCatalog }

        // Updates ONLY this StoreProduct's own fields (CurrentPrice, LastPriceCheck, LastUpdatedAt,
        // plus a PriceHistory row when the price moved). Never touches the Products table.
        private PriceCheckOutcome ProcessOne(StoreProduct storeProduct, string? modelNumber, IReadOnlyDictionary<string, decimal> currentPricesByModelNumber)
        {
            DateTime now = DateTime.UtcNow;

            if (string.IsNullOrEmpty(modelNumber) || !currentPricesByModelNumber.TryGetValue(modelNumber, out decimal newPrice))
            {
                // Not present in this run's Unbxd catalog fetch (e.g. it fell outside MaxPages, or
                // Extra no longer lists it under this category/search). We don't have a reliable
                // price for it this run - stamp LastPriceCheck/LastUpdatedAt for record-keeping,
                // but do NOT change CurrentPrice, IsActive, or anything else.
                storeProduct.LastPriceCheck = now;
                storeProduct.LastUpdatedAt = now;

                _logger.LogInformation(
                    "Product {storeProductId} | ModelNumber={modelNumber} | Not found in this run's Unbxd catalog fetch - left untouched otherwise.",
                    storeProduct.StoreProductId, modelNumber);

                return PriceCheckOutcome.NotFoundInCatalog;
            }

            decimal oldPrice = storeProduct.CurrentPrice;

            storeProduct.LastPriceCheck = now;
            storeProduct.LastUpdatedAt = now;

            if (Math.Abs(newPrice - oldPrice) >= 0.01m)
            {
                storeProduct.CurrentPrice = newPrice;

                _context.PriceHistories.Add(new PriceHistory
                {
                    StoreProductId = storeProduct.StoreProductId,
                    Price = newPrice,
                    RecordedAt = now
                });

                _logger.LogInformation(
                    "Product {storeProductId} | PRICE CHANGED {old} -> {new}",
                    storeProduct.StoreProductId, oldPrice, newPrice);

                return PriceCheckOutcome.Updated;
            }

            _logger.LogInformation(
                "Product {storeProductId} | Price unchanged ({price})",
                storeProduct.StoreProductId, oldPrice);

            return PriceCheckOutcome.Unchanged;
        }

        // Fetches the Unbxd category-search catalog page by page (same API/pattern
        // ExtraDiscoveryService uses) and returns the LAST price seen per ModelNumber (falling back
        // to uniqueId when modelNumber is missing, same as discovery). This is read-only: it never
        // touches the database.
        private async Task<Dictionary<string, decimal>> FetchCurrentPricesFromUnbxdAsync()
        {
            var pricesByModelNumber = new Dictionary<string, decimal>();

            for (int page = 0; page < _settings.MaxPages; page++)
            {
                string pagedUrl = $"{_settings.BaseApiUrl}&page={page}";

                HttpResponseMessage response;
                try
                {
                    response = await _httpClient.GetAsync(pagedUrl);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "ExtraPrice: catalog request failed for page {page}. Stopping catalog fetch.", page);
                    break;
                }

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("ExtraPrice: catalog page {page} returned {status}. Stopping catalog fetch.", page, response.StatusCode);
                    break;
                }

                string jsonResponse = await response.Content.ReadAsStringAsync();

                List<JsonElement> products;
                try
                {
                    using var doc = JsonDocument.Parse(jsonResponse);
                    var productsElement = doc.RootElement.GetProperty("response").GetProperty("products");
                    // Clone - "doc" is disposed at the end of this try block, and holding raw
                    // JsonElements from a disposed JsonDocument throws ObjectDisposedException.
                    products = productsElement.EnumerateArray().Select(e => e.Clone()).ToList();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "ExtraPrice: could not parse catalog response for page {page}. Stopping catalog fetch.", page);
                    break;
                }

                if (products.Count == 0)
                {
                    break;
                }

                foreach (var product in products)
                {
                    string modelNumber = GetSafeString(product, "modelNumber");
                    if (string.IsNullOrEmpty(modelNumber)) modelNumber = GetSafeString(product, "uniqueId");
                    if (string.IsNullOrEmpty(modelNumber)) continue;

                    decimal price = product.TryGetProperty("price", out var p) ? p.GetDecimal() : 0;
                    if (price == 0) continue;

                    pricesByModelNumber[modelNumber] = price;
                }

                if (page < _settings.MaxPages - 1)
                {
                    await Task.Delay(_settings.DelayMsBetweenPages);
                }
            }

            _logger.LogInformation("ExtraPrice: fetched {count} priced product(s) from the Unbxd catalog.", pricesByModelNumber.Count);

            return pricesByModelNumber;
        }

        private string GetSafeString(JsonElement element, string propertyName)
        {
            if (element.TryGetProperty(propertyName, out var prop))
                return prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? "" : (prop.ValueKind == JsonValueKind.Array && prop.GetArrayLength() > 0 ? prop[0].ToString() : "");
            return "";
        }
    }
}