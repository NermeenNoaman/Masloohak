using HtmlAgilityPack;
using Masloohak.Core.Entities;
using Masloohak.Core.Interfaces;
using Masloohak.Infrastructure.Data;
using Masloohak.Infrastructure.Scraping.Common;
using Masloohak.Infrastructure.Scraping.Noon; // NEW - for NoonProductTypeClassifier
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Class_Library.Scraping.Noon
{
    // ==================================================================================
    // NoonDiscoveryService
    //
    // (Original header comments unchanged - see prior revisions for full context.)
    //
    // NEW (this revision - SPLIT-VS-NON-SPLIT FILTERING ONLY):
    //   Noon's search results/details include AC types the client does not want kept active
    //   (Window, Portable, Floor Standing, Cassette, Tower, etc.). NoonProductTypeClassifier
    //   (new, standalone file) makes that determination purely from title text. This service now
    //   calls it in exactly three places, all additive, nothing else changed:
    //     1) New-product creation: a non-Split product is still saved (so its code is recorded
    //        and never re-discovered as "new" every run), but with IsActive=false and without
    //        going through brand/model/specs parsing or the MinimumPrice check.
    //     2) Reactivation of a previously-inactive product: if the product is found again with a
    //        valid price but its title says non-Split, it is NOT reactivated - stays inactive.
    //     3) Duplicate-update of an already-known product: if a re-discovered title now indicates
    //        non-Split (e.g. listing was re-titled), the existing StoreProduct is forced inactive.
    //   Image extraction, Arabic name extraction, batching, IsDetailsFetched semantics, and price
    //   logic are untouched.
    //
    // NEW (this revision - Product.Specs -> Product.FeatureEn MIGRATION ONLY):
    //   Product.Specs no longer exists on the entity/schema side. The two places in this file
    //   that used to write to it (duplicate-product update, and new-product creation) now write
    //   the exact same English title-derived text to Product.FeatureEn instead. Nothing else
    //   changed: same source data (updDetails/details from ParseTitleForBrandModelAndDetails,
    //   itself unchanged), same join logic, same null-vs-empty behavior. FeatureAr is untouched
    //   here - Discovery has no Arabic-locale data available at this stage; that is populated
    //   later by NoonUpdateDetailsService's Arabic fallback fetch.
    // ==================================================================================
    public class NoonDiscoveryService : IScraperService
    {
        private const int FallbackCategoryId = 5;
        private const string CategoryNameToMatch = "Air Conditioners";
        private const string StoreNameToMatch = "Noon";

        private static int? _cachedCategoryId;
        private static int? _cachedStoreId;
        private static readonly SemaphoreSlim _cacheLock = new SemaphoreSlim(1, 1);

        private static readonly string[] CaptchaIndicators = new[]
        {
            "captcha",
            "access denied",
            "are you a human",
            "unusual traffic",
            "robot check"
        };

        private const int BasicCreditCost = 1;
        private const int ProtectedCreditCost = 10;

        private readonly MasloohakDbContext _context;
        private readonly ILogger<NoonDiscoveryService> _logger;
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly NoonDiscoverySettings _settings;

        public NoonDiscoveryService(MasloohakDbContext context, ILogger<NoonDiscoveryService> logger, IConfiguration configuration, IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;
            _httpClient = httpClientFactory.CreateClient("ZenRows");
            _apiKey = configuration["ZenRows:ApiKey"] ?? throw new ArgumentNullException("ZenRows API Key is missing.");

            _settings = configuration.GetSection("NoonDiscovery").Get<NoonDiscoverySettings>() ?? new NoonDiscoverySettings();
            if (_settings.SearchKeywords == null || _settings.SearchKeywords.Count == 0)
            {
                _logger.LogWarning("NoonDiscovery:SearchKeywords is missing or empty in configuration. Falling back to the built-in default keyword list.");
                _settings.SearchKeywords = new NoonDiscoverySettings().SearchKeywords;
            }
        }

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

            int basicRequests = 0;
            int protectedRequests = 0;
            int escalatedRequests = 0;

            try
            {
                var keywordsToProcess = _settings.SearchKeywords.Take(1).ToList();

                _logger.LogInformation(
                    "Noon Discovery Started [TEST MODE: single keyword]. Keywords configured: {configuredCount}, Keywords this run: {runCount}, MaxPagesPerKeyword: {maxPages}, MinimumPrice: {minPrice} SAR",
                    _settings.SearchKeywords.Count, keywordsToProcess.Count, _settings.MaxPagesPerKeyword, _settings.MinimumPrice);

                int categoryId = await GetCategoryIdAsync();
                int storeId = await GetStoreIdAsync();

                var existingStoreProductsByCode = await _context.StoreProducts
                    .Where(sp => sp.StoreId == storeId)
                    .Include(sp => sp.Product)
                    .ToDictionaryAsync(sp => sp.Asin, sp => sp);

                var discoveredCodes = existingStoreProductsByCode.Keys.ToHashSet();

                var inactiveStoreProductsByCode = existingStoreProductsByCode
                    .Where(kvp => !kvp.Value.IsActive)
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

                int keywordsSearched = 0;
                int pagesCrawled = 0;
                int productsSeen = 0;
                int duplicateCodes = 0;
                int uniqueProducts = 0;
                int skippedBelowMinPrice = 0;
                int skippedNoCode = 0;
                int skippedNonSplitAc = 0; // NEW
                int totalSaved = 0;
                int reactivatedProducts = 0;

                foreach (var keyword in keywordsToProcess)
                {
                    keywordsSearched++;
                    int page = 1;

                    var keywordProducts = new List<(Product product, StoreProduct storeProduct)>();
                    int keywordReactivatedCount = 0;
                    int keywordDuplicatesUpdated = 0;
                    int keywordPagesCrawled = 0;
                    bool keywordEscalatedAny = false;

                    while (page <= _settings.MaxPagesPerKeyword)
                    {
                        string pageUrl = BuildSearchPageUrl(keyword, page);

                        _logger.LogInformation(
                            "Noon Discovery Request:\nKeyword: {keyword}\nPage: {page}\nMode: Basic",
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
                                "Keyword '{keyword}' page {page}: request failed even after fallback attempt ({finalMode}): {status}",
                                keyword, page, fetchResult.FinalMode, fetchResult.StatusCode);
                            break;
                        }

                        string html = fetchResult.Body!;
                        pagesCrawled++;
                        keywordPagesCrawled++;

                        var cards = ExtractProductCards(html);

                        if (cards.Count == 0)
                        {
                            _logger.LogInformation("Keyword '{keyword}' page {page}: no products found. Moving to next keyword.", keyword, page);
                            break;
                        }

                        _logger.LogInformation(
                            "Keyword '{keyword}' | Page {page} | Mode: {mode} | Items: {count} | First code: {firstCode}",
                            keyword, page, fetchResult.FinalMode, cards.Count, cards[0].ProductCode ?? "(none)");

                        foreach (var item in cards)
                        {
                            productsSeen++;

                            string code = item.ProductCode ?? "";
                            if (string.IsNullOrEmpty(code))
                            {
                                skippedNoCode++;
                                continue;
                            }

                            // Reactivation.
                            if (inactiveStoreProductsByCode.TryGetValue(code, out var inactiveStoreProduct))
                            {
                                if (item.Price > 0)
                                {
                                    // NEW: never reactivate a non-Split AC, even though it's back
                                    // in stock / found again on this run.
                                    if (!NoonProductTypeClassifier.IsSplitAirConditioner(item.Title))
                                    {
                                        skippedNonSplitAc++;
                                        _logger.LogInformation(
                                            "Keyword '{keyword}': previously inactive product code {code} found again but classified as a non-Split air conditioner ('{title}') - staying inactive, not reactivated.",
                                            keyword, code, item.Title ?? "(no title)");
                                        continue;
                                    }

                                    inactiveStoreProduct.CurrentPrice = item.Price;
                                    inactiveStoreProduct.IsActive = true;
                                    inactiveStoreProduct.LastUpdatedAt = DateTime.UtcNow;

                                    await _context.PriceHistories.AddAsync(new PriceHistory
                                    {
                                        StoreProductId = inactiveStoreProduct.StoreProductId,
                                        Price = item.Price,
                                        RecordedAt = DateTime.UtcNow
                                    });

                                    inactiveStoreProductsByCode.Remove(code);

                                    reactivatedProducts++;
                                    keywordReactivatedCount++;
                                    continue;
                                }
                            }

                            // Duplicate (already exists for this store).
                            if (existingStoreProductsByCode.TryGetValue(code, out var existingStoreProductForUpdate))
                            {
                                duplicateCodes++;
                                keywordDuplicatesUpdated++;

                                var existingProduct = existingStoreProductForUpdate.Product;
                                var (updBrand, _, updDetails) = ParseTitleForBrandModelAndDetails(item.Title ?? "");

                                if (existingProduct != null)
                                {
                                    if (!string.IsNullOrWhiteSpace(item.Title))
                                        existingProduct.ProductNameEn = item.Title;

                                    if (!string.IsNullOrWhiteSpace(updBrand))
                                        existingProduct.Brand = updBrand;

                                    if (updDetails.Count > 0)
                                        existingProduct.FeatureEn = string.Join(Environment.NewLine, updDetails);
                                }

                                if (!string.IsNullOrEmpty(item.Url))
                                    existingStoreProductForUpdate.OriginalUrl = item.Url;

                                if (item.Price > 0 && item.Price != existingStoreProductForUpdate.CurrentPrice)
                                {
                                    await _context.PriceHistories.AddAsync(new PriceHistory
                                    {
                                        StoreProductId = existingStoreProductForUpdate.StoreProductId,
                                        Price = item.Price,
                                        RecordedAt = DateTime.UtcNow
                                    });
                                    existingStoreProductForUpdate.CurrentPrice = item.Price;
                                }

                                // NEW: re-validate product type on every re-discovery of an
                                // already-known product. Forced inactive if the (possibly
                                // updated) title no longer describes a genuine Split AC.
                                if (!NoonProductTypeClassifier.IsSplitAirConditioner(item.Title))
                                {
                                    skippedNonSplitAc++;
                                    existingStoreProductForUpdate.IsActive = false;
                                }

                                existingStoreProductForUpdate.LastUpdatedAt = DateTime.UtcNow;

                                continue;
                            }

                            if (!discoveredCodes.Add(code))
                            {
                                duplicateCodes++;
                                continue;
                            }

                            uniqueProducts++;

                            // NEW: non-Split AC - save as inactive immediately, skip brand/model/
                            // specs parsing and the MinimumPrice check entirely (no further
                            // processing, per requirement).
                            if (!NoonProductTypeClassifier.IsSplitAirConditioner(item.Title))
                            {
                                skippedNonSplitAc++;

                                _logger.LogInformation(
                                    "Keyword '{keyword}': product code {code} classified as a non-Split air conditioner ('{title}') - saved as inactive, no further processing.",
                                    keyword, code, item.Title ?? "(no title)");

                                var nonSplitProduct = new Product
                                {
                                    ProductNameEn = item.Title ?? "No Title",
                                    ProductNameAr = "",
                                    CategoryId = categoryId,
                                    CreatedAt = DateTime.UtcNow,
                                   
                                };

                                string nonSplitOriginalUrl = !string.IsNullOrEmpty(item.Url) ? item.Url : $"https://www.noon.com/p/{code}";

                                var nonSplitStoreProduct = new StoreProduct
                                {
                                    Asin = code,
                                    StoreId = storeId,
                                    OriginalUrl = nonSplitOriginalUrl,
                                    CurrentPrice = item.Price,
                                    IsActive = false,
                                    IsDetailsFetched = false,
                                    ImageUrl = null,
                                    LastUpdatedAt = DateTime.UtcNow
                                };

                                keywordProducts.Add((nonSplitProduct, nonSplitStoreProduct));
                                continue;
                            }

                            if (item.Price < _settings.MinimumPrice)
                            {
                                skippedBelowMinPrice++;
                                continue;
                            }

                            var (brand, model, details) = ParseTitleForBrandModelAndDetails(item.Title ?? "");

                            string originalUrl = !string.IsNullOrEmpty(item.Url) ? item.Url : $"https://www.noon.com/p/{code}";

                            var product = new Product
                            {
                                ProductNameEn = item.Title ?? "No Title",
                                ProductNameAr = "",
                                CategoryId = categoryId,
                                CreatedAt = DateTime.UtcNow,
                                Brand = brand,
                                ModelNumber = model,
                                FeatureEn = details.Count > 0 ? string.Join(Environment.NewLine, details) : null,
                               
                            };

                            var storeProduct = new StoreProduct
                            {
                                Asin = code,
                                StoreId = storeId,
                                OriginalUrl = originalUrl,
                                CurrentPrice = item.Price,
                                IsActive = true,
                                IsDetailsFetched = false,
                                ImageUrl = null,
                                LastUpdatedAt = DateTime.UtcNow
                            };

                            keywordProducts.Add((product, storeProduct));
                        }

                        page++;

                        if (page <= _settings.MaxPagesPerKeyword)
                        {
                            await ZenRowsHelper.RandomDelayAsync();
                        }
                    }

                    if (!keywordEscalatedAny)
                    {
                        _logger.LogInformation(
                            "Noon Discovery Basic succeeded.\nKeyword = {keyword}\nPages Crawled = {pagesCrawled}\nNo Protected escalation required.",
                            keyword, keywordPagesCrawled);
                    }

                    if (keywordProducts.Count > 0 || keywordReactivatedCount > 0 || keywordDuplicatesUpdated > 0)
                    {
                        try
                        {
                            using var transaction = await _context.Database.BeginTransactionAsync();
                            try
                            {
                                foreach (var (product, _) in keywordProducts)
                                    await _context.Products.AddAsync(product);
                                await _context.SaveChangesAsync();

                                foreach (var (product, storeProduct) in keywordProducts)
                                {
                                    storeProduct.ProductId = product.ProductId;
                                    await _context.StoreProducts.AddAsync(storeProduct);
                                }
                                await _context.SaveChangesAsync();

                                foreach (var (_, storeProduct) in keywordProducts)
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
                                totalSaved += keywordProducts.Count;

                                if (keywordProducts.Count > 0)
                                {
                                    _logger.LogInformation(
                                        "Keyword '{keyword}': saved {count} new Noon product(s) to the database, each with an initial PriceHistory row.",
                                        keyword, keywordProducts.Count);
                                }
                                if (keywordReactivatedCount > 0)
                                {
                                    _logger.LogInformation(
                                        "Keyword '{keyword}': reactivated {count} previously inactive Noon product(s).",
                                        keyword, keywordReactivatedCount);
                                }
                                if (keywordDuplicatesUpdated > 0)
                                {
                                    _logger.LogInformation(
                                        "Keyword '{keyword}': refreshed {count} already-known Noon product(s) for this store instead of re-creating them.",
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
                            _logger.LogError(saveEx,
                                "Failed to save {newCount} new product(s), {reactivatedCount} reactivated product(s), and/or {updatedCount} refreshed duplicate(s) discovered for keyword '{keyword}'. Continuing with the next keyword.",
                                keywordProducts.Count, keywordReactivatedCount, keywordDuplicatesUpdated, keyword);
                        }
                    }
                }

                stopwatch.Stop();

                _logger.LogInformation(
                    "Noon Discovery Finished\n" +
                    "Keywords Searched: {keywords}\n" +
                    "Pages Crawled: {pages}\n" +
                    "Products Seen: {seen}\n" +
                    "Duplicate Codes: {dup}\n" +
                    "Unique Products: {unique}\n" +
                    "Saved Products: {saved}\n" +
                    "Reactivated Products: {reactivated}\n" +
                    "Skipped (<{minPrice} SAR): {skippedPrice}\n" +
                    "Skipped (No Product Code): {skippedNoCode}\n" +
                    "Skipped (Non-Split AC): {skippedNonSplit}\n" +
                    "Execution Time: {time}",
                    keywordsSearched, pagesCrawled, productsSeen, duplicateCodes, uniqueProducts,
                    totalSaved, reactivatedProducts, _settings.MinimumPrice, skippedBelowMinPrice, skippedNoCode,
                    skippedNonSplitAc,
                    stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));

                int totalRequests = basicRequests + protectedRequests;
                int estimatedCreditsUsed = (basicRequests * BasicCreditCost) + (protectedRequests * ProtectedCreditCost);
                int estimatedCreditsIfAllProtected = totalRequests * ProtectedCreditCost;
                int estimatedCreditsSaved = estimatedCreditsIfAllProtected - estimatedCreditsUsed;

                _logger.LogInformation(
                    "Noon Discovery Summary\n\n" +
                    "Basic Requests: {basic}\n" +
                    "Protected Requests: {protectedCount}\n" +
                    "Escalated Requests: {escalated}\n\n" +
                    "Credits Saved Estimate\n" +
                    "Estimated Credits Used = {used}\n" +
                    "Estimated Credits if everything were Protected = {allProtected}\n" +
                    "Estimated Credits Saved = {saved}",
                    basicRequests, protectedRequests, escalatedRequests,
                    estimatedCreditsUsed, estimatedCreditsIfAllProtected, estimatedCreditsSaved);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CRITICAL_ERROR during Noon discovery.");
            }
        }

        private async Task<DiscoveryFetchResult> FetchSearchPageWithFallbackAsync(string keyword, int page, string pageUrl)
        {
            string basicUrl = ZenRowsHelper.BuildUrl(_apiKey, pageUrl, autoparse: false, premiumProxy: false);

            var basicResult = await GetWithRetryAsync(basicUrl);
            var classification = ClassifyResult(basicResult);

            if (!classification.HasIssue)
            {
                return new DiscoveryFetchResult
                {
                    Success = basicResult.Success,
                    Body = basicResult.Body,
                    StatusCode = basicResult.StatusCode,
                    FinalMode = "Basic",
                    Escalated = false
                };
            }

            if (!classification.IsHardBlockEvidence)
            {
                _logger.LogWarning(
                    "Keyword '{keyword}' page {page}: ambiguous Basic failure ({reason}). Retrying Basic once before considering Protected.",
                    keyword, page, classification.Reason);

                var basicRetryResult = await GetWithRetryAsync(basicUrl);
                var retryClassification = ClassifyResult(basicRetryResult);

                if (!retryClassification.HasIssue)
                {
                    return new DiscoveryFetchResult
                    {
                        Success = basicRetryResult.Success,
                        Body = basicRetryResult.Body,
                        StatusCode = basicRetryResult.StatusCode,
                        FinalMode = "Basic",
                        Escalated = false
                    };
                }

                classification = retryClassification;
            }

            _logger.LogWarning(
                "Noon Discovery Escalated\nKeyword: {keyword}\nPage: {page}\nReason: {reason}",
                keyword, page, classification.Reason);

            string protectedUrl = ZenRowsHelper.BuildUrl(_apiKey, pageUrl, autoparse: false, premiumProxy: true);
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

        private async Task<ZenRowsCallResult> GetWithRetryAsync(string url)
        {
            var (success, body, statusCode, _) = await ZenRowsHelper.GetWithRetryAsync(_httpClient, url, _logger);
            return new ZenRowsCallResult { Success = success, Body = body, StatusCode = statusCode };
        }

        private ResultClassification ClassifyResult(ZenRowsCallResult result)
        {
            if (!result.Success)
            {
                if (result.StatusCode == HttpStatusCode.Forbidden || result.StatusCode == HttpStatusCode.ServiceUnavailable)
                {
                    return ResultClassification.Hard($"Request blocked by Noon (status: {result.StatusCode}).");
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
                    return ResultClassification.Hard("CAPTCHA / block page detected.");
                }
            }

            try
            {
                var doc = new HtmlDocument();
                doc.LoadHtml(result.Body);

                bool hasAnyCardMarkup = doc.DocumentNode.SelectSingleNode(NoonSelectors.ProductCardXPath) != null;
                if (!hasAnyCardMarkup)
                {
                    return ResultClassification.Hard("Missing expected search-results card markup entirely.");
                }
            }
            catch (Exception ex)
            {
                return ResultClassification.Soft($"Search page could not be parsed as HTML ({ex.GetType().Name}).");
            }

            return ResultClassification.Ok();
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
            public HttpStatusCode? StatusCode { get; set; }
            public string FinalMode { get; set; } = "Basic";
            public bool Escalated { get; set; }
        }

        private class ZenRowsCallResult
        {
            public bool Success { get; set; }
            public string? Body { get; set; }
            public HttpStatusCode? StatusCode { get; set; }
        }

        private string BuildSearchPageUrl(string keyword, int page)
        {
            string encodedKeyword = Uri.EscapeDataString(keyword);
            string baseUrl = $"https://www.noon.com/saudi-en/search/?q={encodedKeyword}";
            return page <= 1 ? baseUrl : $"{baseUrl}&page={page}";
        }

        private List<NoonRawProduct> ExtractProductCards(string html)
        {
            var results = new List<NoonRawProduct>();

            var doc = new HtmlDocument();
            doc.LoadHtml(html);

            var cardNodes = doc.DocumentNode.SelectNodes(NoonSelectors.ProductCardXPath);
            if (cardNodes == null) return results;

            foreach (var card in cardNodes)
            {
                try
                {
                    var nameNode = card.SelectSingleNode(NoonSelectors.ProductNameXPath);
                    string? title = nameNode?.GetAttributeValue("title", null);
                    if (string.IsNullOrWhiteSpace(title))
                        title = nameNode != null ? HtmlEntity.DeEntitize(nameNode.InnerText)?.Trim() : null;

                    var linkNode = card.SelectSingleNode(NoonSelectors.ProductLinkXPath);
                    string? href = linkNode?.GetAttributeValue("href", null);
                    string? fullUrl = NormalizeNoonUrl(href);

                    decimal price = 0;
                    var priceContainer = card.SelectSingleNode(NoonSelectors.ProductPriceContainerXPath);
                    if (priceContainer != null)
                    {
                        var amountNode = priceContainer.SelectSingleNode(NoonSelectors.ProductPriceAmountXPath);
                        string? amountText = amountNode != null ? HtmlEntity.DeEntitize(amountNode.InnerText) : null;
                        price = ParsePrice(amountText);
                    }

                    string? code = fullUrl != null ? ExtractProductCodeFromUrl(fullUrl) : null;

                    results.Add(new NoonRawProduct
                    {
                        ProductCode = code,
                        Title = title,
                        Url = fullUrl,
                        Price = price
                    });
                }
                catch (Exception)
                {
                    continue;
                }
            }

            return results;
        }

        private string? NormalizeNoonUrl(string? href)
        {
            if (string.IsNullOrWhiteSpace(href)) return null;
            if (href.StartsWith("http://") || href.StartsWith("https://")) return href;
            return "https://www.noon.com" + (href.StartsWith("/") ? href : "/" + href);
        }

        private string? ExtractProductCodeFromUrl(string url)
        {
            var match = Regex.Match(url, NoonSelectors.ProductCodeUrlPattern);
            return match.Success ? match.Groups[1].Value : null;
        }

        private decimal ParsePrice(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            var digitsOnly = new string(text.Where(c => char.IsDigit(c) || c == '.').ToArray());
            return decimal.TryParse(digitsOnly, out var parsed) ? parsed : 0;
        }

        private (string? brand, string? model, List<string> details) ParseTitleForBrandModelAndDetails(string title)
        {
            var details = new List<string>();
            if (string.IsNullOrWhiteSpace(title)) return (null, null, details);

            string? brand = title.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

            var modelMatch = Regex.Match(title, NoonSelectors.ModelNumberGuessPattern);
            string? model = modelMatch.Success ? modelMatch.Value : null;

            var rawParts = title.Split(new[] { ',', '-' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in rawParts)
            {
                var trimmed = part.Trim();
                if (trimmed.Length > 0 && !string.Equals(trimmed, brand, StringComparison.OrdinalIgnoreCase))
                    details.Add(trimmed);
            }

            return (brand, model, details);
        }

        public async Task UpdateProductDetailsAsync(int id, string url) => await Task.CompletedTask;
        public async Task UpdateProductPriceAsync(int id, string url) => await Task.CompletedTask;
    }
}