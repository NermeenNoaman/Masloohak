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

namespace Masloohak.Infrastructure.Scraping.Extra
{
    // Bound from the "ExtraDiscovery" section of appsettings.json.
    // Defaults here are only a safety net for local/dev environments that haven't
    // added the section yet - the primary source of truth is configuration, not this class.
    public class ExtraDiscoverySettings
    {
        public string BaseApiUrl { get; set; } =
            "https://search.unbxd.io/8fb45132f31d81ab46966cc135c24430/ss-unbxd-auk-extra-saudi-ar-prod11541714990564/search?stats=price&selectedfacet=true&facet.multiselect=true&rows=24&q=Split+Air+Conditioners&filter=type%3APRODUCT&version=V2";
        public int MaxPages { get; set; } = 20;
        public int DelayMsBetweenPages { get; set; } = 2000;
    }

    // ==================================================================================
    // ExtraDiscoveryService
    //
    // Same architecture as SacoDiscoveryService: resolves Category/Store once (cached
    // statics), deactivates all of this store's StoreProducts up front and reactivates as
    // hits come back in, batches Product/StoreProduct/PriceHistory saves per page inside a
    // transaction instead of a SaveChangesAsync per item, tracks duplicate detection +
    // reactivation, and logs a final statistics summary (pages crawled, requests made,
    // failed requests, products seen, skipped, duplicates this run, unique products, new,
    // updated, reactivated, saved, price-history rows, execution time).
    //
    // The ONLY intentional divergence from Saco is the definition of "duplicate":
    //   - "duplicate" is defined ONLY as: same StoreId (this store) AND same ModelNumber.
    //     That is looked up against an in-memory dictionary built from THIS store's existing
    //     StoreProducts only - never against Products globally, and never shared across
    //     stores the way Saco shares a single Product row by ModelNumber alone.
    //   - Same Store + same ModelNumber  -> treated as a duplicate: the existing
    //     StoreProduct is updated (CurrentPrice, ImageUrl, OriginalUrl, IsActive = true,
    //     IsDetailsFetched = true, LastUpdatedAt); its linked Product is left untouched, and
    //     no new Product is created.
    //   - Different Store + same ModelNumber -> NOT a duplicate: a brand-new Product row is
    //     created (even though a Product with that ModelNumber already exists for another
    //     store), plus a new StoreProduct linked to it. ModelNumber is intentionally not
    //     unique in the database; matching products across stores by ModelNumber is done
    //     later on the website, not by sharing a Product row.
    //   - Either way, a PriceHistory row is appended for new StoreProducts unconditionally,
    //     and for existing ones only when the price actually changed.
    //
    // It NEVER touches LastPriceCheck - that column stays NULL until
    // ExtraUpdatePriceService checks the product for the first time. This mirrors
    // AmazonDiscoveryService leaving IsDetailsFetched = false for
    // AmazonProductDetailsService to pick up later.
    //
    // NOTE (Specs -> Feature migration): Product.Specs has been removed from the schema.
    // The English feature list Unbxd returns under "productFeaturesEn" now populates
    // Product.FeatureEn (still JSON-serialized, same shape as before). Extra's API
    // response has no Arabic equivalent of that field (only nameAr/summaryAr - title and
    // summary, not features) - Product.FeatureAr is intentionally left unset here since no
    // genuine Arabic feature source exists in this integration.
    // ==================================================================================
    public class ExtraDiscoveryService : IScraperService
    {
        // Fallback used only if the DB lookup below fails (e.g. category was renamed/removed).
        private const int FallbackCategoryId = 5;
        private const string CategoryNameToMatch = "conditioner"; // TODO: confirm this matches Category.Name in your DB (matched via Contains, same as the original ExtraScraperService)
        private const string StoreNameToMatch = "extra"; // TODO: confirm this matches Store.StoreName in your DB (matched via Contains, same as the original ExtraScraperService)

        // Cached across calls within the app's lifetime, same reasoning as Saco: avoid
        // hitting the DB on every job run. Separate static fields from Saco's/Noon's/
        // Amazon's (different class = different statics), so the services never collide.
        private static int? _cachedCategoryId;
        private static int? _cachedStoreId;
        private static readonly SemaphoreSlim _cacheLock = new SemaphoreSlim(1, 1);

        private readonly MasloohakDbContext _context;
        private readonly ILogger<ExtraDiscoveryService> _logger;
        private readonly HttpClient _httpClient;
        private readonly ExtraDiscoverySettings _settings;

        public ExtraDiscoveryService(
            MasloohakDbContext context,
            ILogger<ExtraDiscoveryService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;

            // Named client so Extra-specific settings (timeout, headers, etc.) can be configured
            // centrally in Program.cs instead of being duplicated per service instance.
            // NOTE: register a named client called "Extra" in Program.cs
            // (services.AddHttpClient("Extra", c => c.Timeout = TimeSpan.FromMinutes(2));)
            // - if it isn't registered, IHttpClientFactory still returns a usable default client.
            _httpClient = httpClientFactory.CreateClient("Extra");
            if (_httpClient.Timeout == default)
                _httpClient.Timeout = TimeSpan.FromMinutes(2);
            if (!_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
            {
                _httpClient.DefaultRequestHeaders.Add("User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/91.0.4472.124 Safari/537.36");
            }

            _settings = configuration.GetSection("ExtraDiscovery").Get<ExtraDiscoverySettings>() ?? new ExtraDiscoverySettings();
            if (string.IsNullOrWhiteSpace(_settings.BaseApiUrl))
            {
                _logger.LogWarning("ExtraDiscovery:BaseApiUrl is missing or empty in configuration. Falling back to the built-in default URL.");
                _settings.BaseApiUrl = new ExtraDiscoverySettings().BaseApiUrl;
            }
        }

        // Resolves the Air-Conditioners CategoryId once and caches it for subsequent calls.
        // Falls back to FallbackCategoryId if the category can't be found, so the job never hard-fails on this.
        private async Task<int> GetCategoryIdAsync()
        {
            if (_cachedCategoryId.HasValue) return _cachedCategoryId.Value;

            await _cacheLock.WaitAsync();
            try
            {
                if (_cachedCategoryId.HasValue) return _cachedCategoryId.Value;

                var category = await _context.Categories
                    .Where(c => c.Name.ToLower().Contains(CategoryNameToMatch))
                    .Select(c => new { c.CategoryId })
                    .FirstOrDefaultAsync();

                if (category == null)
                {
                    _logger.LogWarning("Category matching '{name}' not found in DB. Falling back to CategoryId={id}.", CategoryNameToMatch, FallbackCategoryId);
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

        // Resolves the "Extra" StoreId once and caches it. Falls back to 1 if not found.
        private async Task<int> GetStoreIdAsync()
        {
            if (_cachedStoreId.HasValue) return _cachedStoreId.Value;

            await _cacheLock.WaitAsync();
            try
            {
                if (_cachedStoreId.HasValue) return _cachedStoreId.Value;

                var store = await _context.Stores
                    .Where(s => s.StoreName.ToLower().Contains(StoreNameToMatch))
                    .Select(s => new { s.StoreId })
                    .FirstOrDefaultAsync();

                if (store == null)
                {
                    _logger.LogWarning("Store matching '{name}' not found in DB. Falling back to StoreId=1.", StoreNameToMatch);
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
            int skippedMissingFields = 0;
            int duplicateModelsThisRun = 0;
            int uniqueProducts = 0;
            int newProducts = 0;
            int updatedProducts = 0;
            int reactivatedProducts = 0;
            int totalSaved = 0;
            int priceHistoryRowsAdded = 0;
            int requestsMade = 0;
            int failedRequests = 0;

            try
            {
                _logger.LogInformation("Extra Discovery Job started. MaxPages: {maxPages}", _settings.MaxPages);

                int categoryId = await GetCategoryIdAsync();
                int storeId = await GetStoreIdAsync();

                // Same reasoning as Saco: deactivate everything up front, then reactivate as
                // hits come back in from the crawl. Anything left inactive at the end of the
                // run genuinely disappeared from Extra's catalog/search results.
                var existingStoreProducts = await _context.StoreProducts
                    .Where(sp => sp.StoreId == storeId)
                    .ToListAsync();
                foreach (var sp in existingStoreProducts) { sp.IsActive = false; }
                await _context.SaveChangesAsync();

                // Build a ModelNumber -> StoreProduct lookup for THIS store only. Unlike
                // Saco's storeProductsByProductId (keyed by ProductId, since Saco shares one
                // Product across stores by ModelNumber), Extra never shares a Product row
                // across stores, so the lookup key here is ModelNumber scoped to this
                // store's own existing StoreProducts - a ModelNumber that only exists under
                // a different store will simply not be found here.
                var existingProductIds = existingStoreProducts.Select(sp => sp.ProductId).ToList();
                var modelNumbersById = await _context.Products
                    .Where(p => existingProductIds.Contains(p.ProductId))
                    .Select(p => new { p.ProductId, p.ModelNumber })
                    .ToListAsync();
                var modelNumberByProductId = modelNumbersById.ToDictionary(x => x.ProductId, x => x.ModelNumber);

                var storeProductsByModelNumber = new Dictionary<string, StoreProduct>(StringComparer.OrdinalIgnoreCase);
                foreach (var sp in existingStoreProducts)
                {
                    if (modelNumberByProductId.TryGetValue(sp.ProductId, out var mn) && !string.IsNullOrEmpty(mn))
                    {
                        storeProductsByModelNumber[mn] = sp;
                    }
                }

                // Duplicate detection within this run - same shape as Saco's
                // discoveredModelNumbers HashSet, keyed by ModelNumber.
                var discoveredModelNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                for (int page = 0; page < _settings.MaxPages; page++)
                {
                    _logger.LogInformation("Extra Discovery Request:\nPage: {page}", page);

                    string pagedUrl = $"{_settings.BaseApiUrl}&page={page}";

                    requestsMade++;
                    HttpResponseMessage response;
                    try
                    {
                        response = await _httpClient.GetAsync(pagedUrl);
                    }
                    catch (Exception ex)
                    {
                        failedRequests++;
                        _logger.LogError(ex, "Extra Discovery: request failed for page {page}. Stopping pagination.", page);
                        break;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        failedRequests++;
                        _logger.LogWarning("Extra Discovery: page {page} returned {status}. Stopping pagination.", page, response.StatusCode);
                        break;
                    }

                    string jsonResponse = await response.Content.ReadAsStringAsync();

                    List<JsonElement> products;
                    try
                    {
                        using var doc = JsonDocument.Parse(jsonResponse);
                        var productsElement = doc.RootElement.GetProperty("response").GetProperty("products");
                        // Clone each element - the source JsonDocument ("doc") is disposed at the
                        // end of this try block, so holding on to its raw JsonElements past that
                        // point (e.g. in the "products" list used below) throws
                        // ObjectDisposedException the first time they're read. Clone() copies the
                        // element into its own independent JsonDocument that outlives "doc".
                        products = productsElement.EnumerateArray().Select(e => e.Clone()).ToList();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Extra Discovery: could not parse response for page {page}. Stopping pagination.", page);
                        break;
                    }

                    if (products.Count == 0)
                    {
                        _logger.LogInformation("Extra Discovery: page {page} returned no products. Stopping pagination.", page);
                        break;
                    }

                    pagesCrawled++;

                    var pageProductsToAdd = new List<Product>();
                    // (product, storeProduct, isNew, price, modelNumber):
                    //   - product is only populated for brand-new Products (needed to read the
                    //     generated ProductId back after the first SaveChangesAsync phase).
                    //   - modelNumber is carried along so newly-created StoreProducts can be
                    //     registered back into storeProductsByModelNumber after a successful commit.
                    var pageStoreProductsPending = new List<(Product product, StoreProduct storeProduct, bool isNew, decimal price, string modelNumber)>();

                    foreach (var product in products)
                    {
                        productsSeen++;

                        string nameAr = GetSafeString(product, "nameAr");
                        string nameEn = GetSafeString(product, "nameEn");
                        string summaryAr = GetSafeString(product, "summaryAr");
                        string summaryEn = GetSafeString(product, "summaryEn");

                        // English feature list - the only feature data Extra's API provides.
                        // There is no "productFeaturesAr" (or equivalent) field in this
                        // response, so there is no genuine Arabic feature source to pull
                        // FeatureAr from here.
                        var features = product.TryGetProperty("productFeaturesEn", out var feat)
                            ? feat.EnumerateArray().Select(x => x.GetString()).ToList()
                            : new List<string>();
                        string featureEnJson = JsonSerializer.Serialize(features);

                        string modelNumber = GetSafeString(product, "modelNumber");
                        if (string.IsNullOrEmpty(modelNumber)) modelNumber = GetSafeString(product, "uniqueId");

                        decimal price = product.TryGetProperty("price", out var p) ? p.GetDecimal() : 0;
                        string imageUrl = GetSafeString(product, "imageUrl");
                        string brand = GetSafeString(product, "brand");
                        string productUrl = GetSafeString(product, "productUrl");

                        if (string.IsNullOrEmpty(nameEn) || price == 0 || string.IsNullOrEmpty(modelNumber))
                        {
                            skippedMissingFields++;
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

                        // "Duplicate" is defined ONLY as: same StoreId (this store) + same
                        // ModelNumber, looked up against THIS store's own in-memory dictionary -
                        // never against Products globally. A ModelNumber that exists only under a
                        // different store will not be found here, so it falls into the "new" branch
                        // below and gets its own independent Product row for Extra.
                        bool foundExisting = storeProductsByModelNumber.TryGetValue(modelNumber, out var existingSp);

                        if (!foundExisting)
                        {
                            var dbProduct = new Product
                            {
                                ProductNameAr = nameAr,
                                ProductNameEn = nameEn,
                                FeatureEn = featureEnJson,
                                // FeatureAr intentionally left unset: Extra's API has no
                                // Arabic feature source (nameAr/summaryAr are title/summary,
                                // not features), so nothing genuine exists to put here.
                                ModelNumber = modelNumber,
                                CategoryId = categoryId,
                                Brand = string.IsNullOrEmpty(brand) ? "Generic" : brand,
                                CreatedAt = DateTime.UtcNow
                            };
                            pageProductsToAdd.Add(dbProduct);

                            var newStoreProduct = new StoreProduct
                            {
                                StoreId = storeId,
                                CurrentPrice = price,
                                ImageUrl = imageUrl,
                                OriginalUrl = productUrl,
                                IsActive = true,
                                IsDetailsFetched = true,
                                LastUpdatedAt = DateTime.UtcNow
                                // LastPriceCheck intentionally left NULL here - only
                                // ExtraUpdatePriceService ever sets it, so a brand-new product is
                                // immediately eligible to be picked up by the next price-check run.
                            };

                            pageStoreProductsPending.Add((dbProduct, newStoreProduct, true, price, modelNumber));
                            newProducts++;
                        }
                        else
                        {
                            // Same Store + same ModelNumber - this is the "duplicate" case: update
                            // ONLY this StoreProduct's own fields (price/url/state). The Product it
                            // is linked to is never touched, recreated, or looked up again here.
                            bool wasInactive = !existingSp.IsActive;
                            existingSp.CurrentPrice = price;
                            existingSp.ImageUrl = imageUrl;
                            existingSp.OriginalUrl = productUrl;
                            existingSp.IsActive = true;
                            existingSp.IsDetailsFetched = true;
                            existingSp.LastUpdatedAt = DateTime.UtcNow;
                            // LastPriceCheck is never touched here - ExtraUpdatePriceService owns that column.

                            pageStoreProductsPending.Add((null, existingSp, false, price, modelNumber));

                            if (wasInactive) reactivatedProducts++;
                            updatedProducts++;
                        }
                    }

                    // Batched save for this page - same three-phase shape as Saco (Products
                    // first so IDs are generated, then StoreProducts, then PriceHistory),
                    // instead of a SaveChangesAsync per item.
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

                                foreach (var (product, storeProduct, isNew, _, _) in pageStoreProductsPending)
                                {
                                    if (isNew)
                                    {
                                        storeProduct.ProductId = product.ProductId;
                                        await _context.StoreProducts.AddAsync(storeProduct);
                                    }
                                }
                                await _context.SaveChangesAsync();

                                foreach (var (_, storeProduct, isNew, price, _) in pageStoreProductsPending)
                                {
                                    // Always record history for brand-new StoreProducts (no prior
                                    // history to compare against). For existing ones, only record
                                    // when the price actually changed - same rule the original
                                    // per-item version used, just evaluated inside the batch.
                                    bool shouldRecord = isNew;
                                    if (!isNew)
                                    {
                                        var lastPrice = await _context.PriceHistories
                                            .Where(ph => ph.StoreProductId == storeProduct.StoreProductId)
                                            .OrderByDescending(ph => ph.RecordedAt)
                                            .FirstOrDefaultAsync();
                                        shouldRecord = lastPrice == null || lastPrice.Price != price;
                                    }

                                    if (shouldRecord)
                                    {
                                        await _context.PriceHistories.AddAsync(new PriceHistory
                                        {
                                            StoreProductId = storeProduct.StoreProductId,
                                            Price = price,
                                            RecordedAt = DateTime.UtcNow
                                        });
                                        priceHistoryRowsAdded++;
                                    }
                                }
                                await _context.SaveChangesAsync();

                                await transaction.CommitAsync();

                                totalSaved += pageStoreProductsPending.Count;

                                foreach (var (product, storeProduct, isNew, _, modelNumber) in pageStoreProductsPending)
                                {
                                    if (isNew) storeProductsByModelNumber[modelNumber] = storeProduct;
                                }

                                _logger.LogInformation(
                                    "Extra Discovery: page {page} - saved {count} product(s) with PriceHistory rows.",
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
                                "Extra Discovery: failed to save page {page}'s batch ({count} product(s)). Continuing with the next page.",
                                page, pageStoreProductsPending.Count);
                        }
                    }

                    // Small delay between page requests, same as the original ExtraScraperService.
                    if (page < _settings.MaxPages - 1)
                    {
                        await Task.Delay(_settings.DelayMsBetweenPages);
                    }
                }

                stopwatch.Stop();

                _logger.LogInformation(
                    "Extra Discovery Finished\n" +
                    "Pages Crawled: {pages}\n" +
                    "Requests Made: {requests}\n" +
                    "Failed Requests: {failedRequests}\n" +
                    "Products Seen: {seen}\n" +
                    "Skipped (Missing Fields): {skipped}\n" +
                    "Duplicate Models This Run: {dup}\n" +
                    "Unique Products: {unique}\n" +
                    "New Products: {newP}\n" +
                    "Updated Products: {updP}\n" +
                    "Reactivated Products: {reactivated}\n" +
                    "Saved Store Products: {saved}\n" +
                    "PriceHistory Rows Added: {priceHistoryRows}\n" +
                    "Execution Time: {time}",
                    pagesCrawled, requestsMade, failedRequests, productsSeen, skippedMissingFields,
                    duplicateModelsThisRun, uniqueProducts, newProducts, updatedProducts, reactivatedProducts,
                    totalSaved, priceHistoryRowsAdded, stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Extra Discovery stopped. Critical Error: {message}", ex.Message);
            }
        }

        private string GetSafeString(JsonElement element, string propertyName)
        {
            if (element.TryGetProperty(propertyName, out var prop))
                return prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? "" : (prop.ValueKind == JsonValueKind.Array && prop.GetArrayLength() > 0 ? prop[0].ToString() : "");
            return "";
        }

        // ExtraDiscoveryService owns discovery only - detail/price updates for a single product
        // are handled by ExtraUpdatePriceService, not here. Kept as no-ops to satisfy IScraperService,
        // exactly like AmazonDiscoveryService does for its own Update* methods.
        public async Task UpdateProductDetailsAsync(int storeProductId, string url) => await Task.CompletedTask;
        public async Task UpdateProductPriceAsync(int storeProductId, string url) => await Task.CompletedTask;
    }
}