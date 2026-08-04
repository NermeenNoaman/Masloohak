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
using System.Net.Http;
using System.Threading.Tasks;

namespace Masloohak.Infrastructure.Scraping.Noon
{
    // Bound from the "NoonPrice" section of appsettings.json (add it if missing).
    // Same default BatchSize as AmazonPriceSettings - deliberately not changed.
    public class NoonPriceSettings
    {
        public int BatchSize { get; set; } = 50;
    }

    /// <summary>
    /// Refreshes CurrentPrice for existing active Noon StoreProducts and appends a PriceHistory
    /// row whenever the price actually changes. Never inserts new Products/StoreProducts, never
    /// deletes rows - it only updates existing ones (or flips IsActive=false when Noon itself no
    /// longer has the product, or when a product is found to be temporarily out of stock). Does
    /// not touch NoonDiscoveryService or NoonUpdateDetailsService.
    ///
    /// This is a deliberate mirror of AmazonPriceService - same batching shape, same Basic ->
    /// Protected escalation rules, same quota cooldown, same statistics/logging shape. The ONLY
    /// things that differ from Amazon's version are: (1) it is filtered to Noon's StoreId only
    /// (StoreId == 2, the same fixed constant used elsewhere in this project - 1 = Amazon,
    /// 2 = Noon - never inferred from OriginalUrl or a Store name lookup), and
    /// (2) the HTML parsing targets Noon's page structure instead of Amazon's.
    ///
    /// COST OPTIMIZATION: every request first tries Basic mode (premium_proxy=false), which
    /// costs roughly 1/10th of Protected mode. UpdatePrice only needs the price element, which is
    /// a structural Noon UI class unrelated to interface language - so Basic mode's response works
    /// exactly as well as Protected's for this job specifically (unlike Discovery/Details, which
    /// stay on Protected because they depend on localized/richer HTML). Only on strong evidence
    /// that Noon blocked the Basic request (403/503, CAPTCHA/robot-check/Cloudflare page,
    /// suspiciously short body, or a "successful" fetch with neither a title nor a price at all)
    /// does it retry ONCE with Protected mode. A page that loaded fine but simply has no price
    /// (out of stock) never triggers this escalation.
    /// </summary>
    public class NoonUpdatePriceService
    {
        private readonly MasloohakDbContext _context;
        private readonly ILogger<NoonUpdatePriceService> _logger;
        private readonly HttpClient _httpClient;
        private readonly string _apiKey;
        private readonly NoonPriceSettings _settings;

        // Noon's StoreId is a fixed, known value in this project (1 = Amazon, 2 = Noon) - not
        // looked up from a Stores table by name. Kept as a single named constant (not a magic
        // number scattered across the file) so every query below filters on it consistently.
        private const int NoonStoreId = 2;

        // --- ZenRows quota-exhaustion cooldown (shared across runs of this service) ---
        private static readonly TimeSpan QuotaCooldown = TimeSpan.FromMinutes(30);
        private static readonly object _quotaStateLock = new object();
        private static DateTime? _lastQuotaExceededAt;

        public NoonUpdatePriceService(
            MasloohakDbContext context,
            ILogger<NoonUpdatePriceService> logger,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory)
        {
            _context = context;
            _logger = logger;
            _httpClient = httpClientFactory.CreateClient("ZenRows"); // same named client Discovery/Details use
            _apiKey = configuration["ZenRows:ApiKey"] ?? throw new ArgumentNullException("ZenRows API Key is missing.");
            _settings = configuration.GetSection("NoonPrice").Get<NoonPriceSettings>() ?? new NoonPriceSettings();
        }

        public async Task UpdateProductPriceAsync()
        {
            var stopwatch = Stopwatch.StartNew();

            if (TryGetQuotaCooldownRemaining(out var cooldownRemaining))
            {
                _logger.LogWarning(
                    "NoonPrice: skipping this run entirely - ZenRows quota was exhausted recently and is " +
                    "still within its {cooldownMinutes}-minute cooldown ({remainingMinutes:0} minute(s) remaining). " +
                    "No DB query or ZenRows requests will be made this run.",
                    QuotaCooldown.TotalMinutes, cooldownRemaining.TotalMinutes);
                return;
            }

            var threshold = DateTime.UtcNow.AddDays(-7);

            var batch = await _context.StoreProducts
                .Where(sp =>
                    sp.StoreId == NoonStoreId &&
                    sp.IsActive &&
                    (
                        sp.LastPriceCheck == null ||
                        sp.LastPriceCheck < threshold
                    ))
                .OrderBy(sp => sp.LastPriceCheck) // nulls (never checked) come first
                .Take(_settings.BatchSize)
                .ToListAsync();

            _logger.LogInformation("NoonPrice: batch of {count} active Noon product(s) (StoreId={storeId}, BatchSize={batchSize}).",
                batch.Count, NoonStoreId, _settings.BatchSize);

            if (batch.Count == 0)
            {
                _logger.LogInformation("NoonPrice: no active Noon products to check this run.");
                return;
            }

            int updated = 0, unchanged = 0, removed = 0, outOfStock = 0, failed = 0, escalatedToProtected = 0;

            long batchSessionId = Random.Shared.NextInt64(1, 99_999);

            const int DelayEveryNProducts = 10;
            const int SaveEveryNProducts = 20;
            int unsavedCount = 0;

            for (int i = 0; i < batch.Count; i++)
            {
                var storeProduct = batch[i];

                try
                {
                    var (outcome, usedProtected) = await ProcessOneAsync(storeProduct, batchSessionId);
                    switch (outcome)
                    {
                        case PriceCheckOutcome.Updated: updated++; break;
                        case PriceCheckOutcome.Unchanged: unchanged++; break;
                        case PriceCheckOutcome.Removed: removed++; break;
                        case PriceCheckOutcome.OutOfStock: outOfStock++; break;
                    }
                    if (usedProtected) escalatedToProtected++;
                    unsavedCount++;
                }
                catch (ZenRowsQuotaExceededException ex)
                {
                    RecordQuotaExceeded();

                    int skippedCount = batch.Count - i;
                    failed += skippedCount;

                    if (unsavedCount > 0)
                    {
                        try
                        {
                            await _context.SaveChangesAsync();
                            _context.ChangeTracker.Clear();
                            unsavedCount = 0;
                        }
                        catch (Exception saveEx)
                        {
                            _logger.LogError(saveEx,
                                "NoonPrice: failed saving pending changes while aborting the batch due to ZenRows quota exhaustion.");
                        }
                    }

                    _logger.LogError(
                        "NoonPrice: ZenRows quota exhausted (AUTH004) - aborting the remaining batch. " +
                        "{skipped} product(s) skipped this run and left retryable (LastPriceCheck untouched). " +
                        "No further ZenRows requests will be made for {cooldownMinutes} minutes.",
                        skippedCount, QuotaCooldown.TotalMinutes);

                    break;
                }
                catch (Exception ex)
                {
                    failed++;
                    _logger.LogWarning(ex,
                        "Product {storeProductId} | Code={code} | Price check FAILED\nReason: {reason}",
                        storeProduct.StoreProductId, storeProduct.Asin, ex.Message);
                }

                bool isLastProduct = i == batch.Count - 1;

                if (unsavedCount >= SaveEveryNProducts || (isLastProduct && unsavedCount > 0))
                {
                    try
                    {
                        await _context.SaveChangesAsync();
                        _context.ChangeTracker.Clear();
                        unsavedCount = 0;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed saving batch.");
                        throw;
                    }
                }

                if (!isLastProduct && (i + 1) % DelayEveryNProducts == 0)
                {
                    await ZenRowsHelper.RandomDelayAsync();
                }
            }

            stopwatch.Stop();
            _logger.LogInformation(
                "NoonPrice batch finished (StoreId={storeId}).\n" +
                "Updated Prices: {updated}\n" +
                "Unchanged Prices: {unchanged}\n" +
                "Removed Products: {removed}\n" +
                "Out Of Stock: {outOfStock}\n" +
                "Failed Requests: {failed}\n" +
                "Escalated To Protected: {escalated}\n" +
                "Total In Batch: {total}\n" +
                "Execution Time: {time}",
                NoonStoreId, updated, unchanged, removed, outOfStock, failed, escalatedToProtected, batch.Count,
                stopwatch.Elapsed.ToString(@"hh\:mm\:ss"));
        }

        private enum PriceCheckOutcome { Updated, Unchanged, Removed, OutOfStock }

        // --- ZenRows quota cooldown helpers -------------------------------------------------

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

        // -------------------------------------------------------------------------------------

        private async Task<(PriceCheckOutcome outcome, bool usedProtected)> ProcessOneAsync(StoreProduct storeProduct, long sessionId)
        {
            string targetUrl = storeProduct.OriginalUrl;
            if (string.IsNullOrWhiteSpace(targetUrl))
                throw new InvalidOperationException("OriginalUrl is empty.");

            const bool AutoParse = false;
            const string ProxyCountry = "sa";

            // --- Attempt 1: Basic mode (premium_proxy=false) - cheap, tried first every time ---
            string basicUrl = ZenRowsHelper.BuildUrl(_apiKey, targetUrl, autoparse: AutoParse, premiumProxy: false, sessionId: sessionId);

            // NOTE: GetWithRetryAsync throws ZenRowsQuotaExceededException directly when ZenRows
            // reports AUTH004 - that exception is allowed to propagate straight out of this method
            // uncaught, whether it happens on the Basic or the escalated Protected attempt, so
            // UpdateProductPriceAsync's dedicated catch clause can abort the whole batch.
            var (success, html, statusCode, contentType) = await ZenRowsHelper.GetWithRetryAsync(_httpClient, basicUrl, _logger);

            bool explicitNotFound = statusCode == System.Net.HttpStatusCode.NotFound;
            bool usedProtected = false;

            // A confirmed 404 is unambiguous - never escalate for it, just handle it as Removed below.
            if (!explicitNotFound && NeedsProtectedEscalation(success, html, statusCode))
            {
                _logger.LogWarning(
                    "Product {storeProductId} | Code={code} | Basic mode looked blocked or returned an " +
                    "incomplete page - retrying ONCE with Protected mode (premium_proxy=true, proxy_country=sa).",
                    storeProduct.StoreProductId, storeProduct.Asin);

                string protectedUrl = ZenRowsHelper.BuildUrl(_apiKey, targetUrl, autoparse: AutoParse, premiumProxy: true,
                    proxyCountry: ProxyCountry, sessionId: sessionId);

                (success, html, statusCode, contentType) = await ZenRowsHelper.GetWithRetryAsync(_httpClient, protectedUrl, _logger);
                usedProtected = true;
                explicitNotFound = statusCode == System.Net.HttpStatusCode.NotFound;
            }

            if (!success && !explicitNotFound)
            {
                // Any OTHER failure (network error, 5xx, etc., even after the Protected retry if one
                // happened) is OUR problem, not evidence the product was removed - never flip IsActive.
                throw new InvalidOperationException(
                    $"ZenRows fetch failed (status={statusCode?.ToString() ?? "none"}, type={contentType ?? "unknown"}, usedProtected={usedProtected}).");
            }

            HtmlDocument? doc = null;
            bool pageParsable = success && !string.IsNullOrWhiteSpace(html);
            if (pageParsable)
            {
                doc = new HtmlDocument();
                doc.LoadHtml(html);
            }

            string? priceText = pageParsable ? TryExtractPriceText(doc!) : null;
            bool titleExists = pageParsable && HasTitle(doc!);

            // ONLY an explicit 404 means "the product page is gone". Missing title/price on an
            // otherwise-successful fetch is NOT treated as removed.
            bool looksRemoved = explicitNotFound;

            DateTime now = DateTime.UtcNow;

            if (looksRemoved)
            {
                storeProduct.IsActive = false;
                storeProduct.LastPriceCheck = now;
                storeProduct.LastUpdatedAt = now;

                _logger.LogInformation(
                    "Product {storeProductId} | Code={code} | REMOVED (404 - page no longer exists)",
                    storeProduct.StoreProductId, storeProduct.Asin);

                return (PriceCheckOutcome.Removed, usedProtected);
            }

            if (priceText == null)
            {
                if (titleExists)
                {
                    // Page exists and has a title, but no price selector at all - out of stock.
                    // NeedsProtectedEscalation() already ensured this case never triggers escalation
                    // (hasTitle=true short-circuits it), so this is reached at most once per product,
                    // straight from the cheap Basic attempt in the normal case.
                    decimal previousPrice = storeProduct.CurrentPrice;

                    storeProduct.CurrentPrice = 0;
                    storeProduct.IsActive = false;
                    storeProduct.LastPriceCheck = now;
                    storeProduct.LastUpdatedAt = now;

                    bool historyRowAdded = false;
                    if (previousPrice != 0m)
                    {
                        _context.PriceHistories.Add(new PriceHistory
                        {
                            StoreProductId = storeProduct.StoreProductId,
                            Price = 0,
                            RecordedAt = now
                        });
                        historyRowAdded = true;
                    }

                    _logger.LogInformation(
                        "Product {storeProductId} | Code={code} | OUT OF STOCK (title found, no price shown) - " +
                        "marked inactive, CurrentPrice=0, PriceHistory {historyNote}.",
                        storeProduct.StoreProductId, storeProduct.Asin,
                        historyRowAdded ? "row added (0)" : "skipped (already 0)");

                    return (PriceCheckOutcome.OutOfStock, usedProtected);
                }

                // Neither title nor price found even after the (already-attempted) Protected
                // escalation - genuinely ambiguous, not treated as removed/out-of-stock.
                throw new InvalidOperationException(
                    $"Product page loaded but neither title nor price could be found (possible CAPTCHA, redirect, or layout change). usedProtected={usedProtected}");
            }

            if (!TryParsePrice(priceText, out decimal newPrice))
            {
                throw new InvalidOperationException($"Price text '{priceText}' could not be parsed as a decimal.");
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
                    "Product {storeProductId} | Code={code} | PRICE CHANGED {old} -> {new}{protectedNote}",
                    storeProduct.StoreProductId, storeProduct.Asin, oldPrice, newPrice,
                    usedProtected ? " (via Protected fallback)" : "");

                return (PriceCheckOutcome.Updated, usedProtected);
            }

            _logger.LogInformation(
                "Product {storeProductId} | Code={code} | Price unchanged ({price}){protectedNote}",
                storeProduct.StoreProductId, storeProduct.Asin, oldPrice,
                usedProtected ? " (via Protected fallback)" : "");

            return (PriceCheckOutcome.Unchanged, usedProtected);
        }

        // Decides whether the Basic-mode attempt shows strong evidence of being blocked, rather
        // than a legitimate product state. Deliberately conservative: a page that loaded fine and
        // has a title (even with no price - out of stock) never triggers this, satisfying the
        // "don't escalate for genuine product states" requirement.
        private bool NeedsProtectedEscalation(bool success, string? html, System.Net.HttpStatusCode? statusCode)
        {
            if (!success) return true; // network/HTTP failure - one Protected retry is worth trying
            if (statusCode == System.Net.HttpStatusCode.Forbidden) return true;          // 403
            if (statusCode == System.Net.HttpStatusCode.ServiceUnavailable) return true; // 503
            if (string.IsNullOrWhiteSpace(html)) return true;
            if (LooksBlockedPage(html)) return true;

            // Loaded successfully and doesn't match a known block-page signature - but if it ALSO
            // has neither a title nor a price, that's "missing expected page structure": still
            // blocking-shaped evidence, since a genuine out-of-stock page always still has a title.
            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            bool hasTitle = HasTitle(doc);
            bool hasPrice = TryExtractPriceText(doc) != null;
            return !hasTitle && !hasPrice;
        }

        // Real Noon product pages are consistently well over a hundred thousand characters; a
        // "successful" response with a suspiciously short body is itself a strong signal of a
        // verify/CAPTCHA/robot-check page rather than the real product page. Combined with a few
        // known literal markers - same family of indicators NoonUpdateDetailsService/Discovery
        // already check for, plus Cloudflare's own interstitial wording.
        private static readonly string[] CaptchaIndicators = new[]
        {
            "captcha",
            "access denied",
            "are you a human",
            "unusual traffic",
            "robot check",
            "cloudflare",
            "attention required",
            "checking your browser"
        };

        private static bool LooksBlockedPage(string html)
        {
            if (html.Length < 10000) return true;

            string lower = html.Length > 5000 ? html.Substring(0, 5000).ToLowerInvariant() : html.ToLowerInvariant();
            foreach (var indicator in CaptchaIndicators)
            {
                if (lower.Contains(indicator)) return true;
            }
            return false;
        }

        // Noon doesn't expose a single stable "productTitle"-style id like Amazon does across every
        // page, so this checks a small set of known candidates for the product title/H1 block.
        private static bool HasTitle(HtmlDocument doc)
        {
            foreach (var xpath in TitleXPaths)
            {
                if (doc.DocumentNode.SelectSingleNode(xpath) != null) return true;
            }
            return false;
        }

        private static readonly string[] TitleXPaths =
        {
            "//h1[@data-qa='pdp-name']",
            "//h1[contains(@class,'productTitle')]",
            "//h1"
        };

        // Candidate price selectors for Noon's product-detail markup, tried in order - first
        // successful match wins, same "try each XPath, return on first hit" shape Amazon uses.
        //
        // Confirmed from live Noon HTML (PDP - product detail page):
        //   <div class="_priceNowCtr_ozb1j_12 ..." data-qa="div-price-now">
        //       <span class="_currency_ozb1j_27 ...">SAR</span>
        //       <span class="_priceNowText_ozb1j_34">1779.00</span>
        //   </div>
        // The "_ozb1j_NN" suffix on every class is a CSS-module build hash that changes between
        // deployments, so we deliberately never match the full class name - only the stable
        // "data-qa" attribute and the stable substring inside the hashed class (contains()).
        private static readonly string[] PriceXPaths =
        {
            // PDP: primary - the dedicated price span inside the stable data-qa container.
            "//div[@data-qa='div-price-now']//span[contains(@class,'priceNowText')]",
            // PDP: fallback - just take the container's own text if the inner span ever changes
            // shape entirely. Currency text ("SAR"/"ر.س") gets stripped later by TryParsePrice.
            "//div[@data-qa='div-price-now']",

            // Listing/search-card layout (data-qa="plp-product-box-price"), kept as a fallback in
            // case OriginalUrl ever resolves to a listing-style fragment instead of a full PDP:
            //   <div data-qa="plp-product-box-price">
            //       <div class="_sellingPrice_1o2w0_13 ...">
            //           <span class="_currency_1o2w0_30 ...">SAR</span>
            //           <strong class="_amount_1o2w0_59">2,194</strong>
            "//div[@data-qa='plp-product-box-price']//strong[contains(@class,'amount')]",
            "//div[@data-qa='plp-product-box-price']",

            // Legacy guesses kept as last-resort fallbacks in case Noon changes the data-qa
            // attributes above; harmless to keep since matching stops at the first hit.
            "//span[contains(@class,'priceNow')]",
            "//div[contains(@class,'priceNow')]",
            "//span[contains(@class,'currentPrice')]",
            "//div[contains(@class,'currentPrice')]",
        };

        private static string? TryExtractPriceText(HtmlDocument doc)
        {
            foreach (var xpath in PriceXPaths)
            {
                var node = doc.DocumentNode.SelectSingleNode(xpath);
                if (node != null)
                {
                    string text = System.Net.WebUtility.HtmlDecode(node.InnerText)?.Trim() ?? string.Empty;
                    if (!string.IsNullOrEmpty(text)) return text;
                }
            }
            return null;
        }

        // Only the current price is extracted (no old/strike-through price, no discount %) -
        // this strips currency labels like "SAR"/"ر.س" the same way Amazon's version strips
        // its own currency/format noise, leaving just the numeric value.
        private static bool TryParsePrice(string text, out decimal price)
        {
            string normalized = NormalizeArabicNumerals(text);
            var digitsAndDot = new string(normalized.Where(c => char.IsDigit(c) || c == '.').ToArray());
            return decimal.TryParse(digitsAndDot, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out price);
        }

        private static string NormalizeArabicNumerals(string input)
        {
            var sb = new System.Text.StringBuilder(input.Length);
            foreach (char c in input)
            {
                if (c >= '\u0660' && c <= '\u0669')
                    sb.Append((char)('0' + (c - '\u0660')));
                else if (c >= '\u06F0' && c <= '\u06F9')
                    sb.Append((char)('0' + (c - '\u06F0')));
                else if (c == '\u066B')
                    sb.Append('.');
                else
                    sb.Append(c);
            }
            return sb.ToString();
        }
    }
}