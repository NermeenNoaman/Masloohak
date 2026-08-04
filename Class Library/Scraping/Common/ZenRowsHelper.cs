using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Masloohak.Infrastructure.Scraping.Common
{
    /// <summary>
    /// Thrown when ZenRows reports that the account's usage/credit limit has been reached
    /// (HTTP 402 with JSON body code == "AUTH004"). This is an account-wide condition, not a
    /// per-request failure, so callers should treat it very differently from an ordinary
    /// transient error: no retry, and typically the whole in-progress batch should be aborted
    /// rather than continuing to burn through (and fail) every remaining request.
    /// </summary>
    public class ZenRowsQuotaExceededException : Exception
    {
        public ZenRowsQuotaExceededException(string message) : base(message) { }
    }

    /// <summary>
    /// Shared ZenRows request plumbing used by Amazon scraping services.
    ///
    /// UPDATED: added a static, process-wide concurrency limiter (SemaphoreSlim) so that
    /// Discovery, ProductDetails, and any other service sharing the same ZenRows API key
    /// never fire more concurrent requests than the ZenRows plan allows. Exceeding the
    /// plan's concurrency limit causes ZenRows to drop/reset connections, which surfaces
    /// as HttpIOException("The response ended prematurely") on the client side.
    ///
    /// Adjust MaxConcurrentZenRowsRequests below to match the concurrency limit shown in
    /// your ZenRows dashboard (Account -> Plan -> Concurrency).
    ///
    /// UPDATED (quota handling): GetWithRetryAsync now detects ZenRows account-usage-limit
    /// responses (HTTP 402 + JSON body code == "AUTH004") and throws
    /// ZenRowsQuotaExceededException immediately instead of retrying or returning success=false.
    /// This is intentional - quota exhaustion is not a transient per-request problem, so retrying
    /// it (or letting the caller treat it like any other failed product) just wastes further
    /// requests and time. Callers (e.g. AmazonPriceService) are expected to catch this specific
    /// exception and abort whatever batch/loop they're running.
    /// </summary>
    public static class ZenRowsHelper
    {
        // Maximum number of ZenRows requests allowed to be in-flight at the same time,
        // across ALL callers (Discovery, ProductDetails, etc.) sharing this API key.
        // Set this to match your ZenRows plan's concurrency limit.
        private const int MaxConcurrentZenRowsRequests = 3;

        private static readonly SemaphoreSlim _concurrencyLimiter =
            new SemaphoreSlim(MaxConcurrentZenRowsRequests, MaxConcurrentZenRowsRequests);

        public static string BuildUrl(string apiKey, string targetUrl, bool autoparse, bool premiumProxy = true,
            bool customHeaders = false, string? proxyCountry = null, long? sessionId = null)
        {
            string url = $"https://api.zenrows.com/v1/?apikey={apiKey}&url={Uri.EscapeDataString(targetUrl)}" +
                          $"&autoparse={(autoparse ? "true" : "false")}&premium_proxy={(premiumProxy ? "true" : "false")}";

            if (customHeaders)
                url += "&custom_headers=true";

            if (!string.IsNullOrWhiteSpace(proxyCountry))
                url += $"&proxy_country={Uri.EscapeDataString(proxyCountry)}";

            if (sessionId.HasValue)
                url += $"&session_id={sessionId.Value}";

            return url;
        }

        public static async Task<(bool success, string? body, HttpStatusCode? statusCode, string? contentType)> GetWithRetryAsync(
            HttpClient httpClient, string url, ILogger logger, int maxAttempts = 3, IDictionary<string, string>? headers = null)
        {
            // Gate every ZenRows call (across all services using this helper) behind the
            // shared semaphore, so we never exceed the plan's concurrency limit regardless
            // of how many callers/threads try to hit ZenRows at once.
            await _concurrencyLimiter.WaitAsync();
            try
            {
                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, url);
                        if (headers != null)
                        {
                            foreach (var kv in headers)
                                request.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                        }

                        LogRequestHeaders(request, logger, attempt);

                        var response = await httpClient.SendAsync(request);
                        var body = await response.Content.ReadAsStringAsync();
                        string? contentType = response.Content.Headers.ContentType?.MediaType;

                        LogResponseDiagnostics(response, body, contentType, logger, attempt);

                        // Account-wide usage limit reached - not a transient/per-request failure.
                        // Throw immediately: no retry, no success=false fallback. The caller is
                        // expected to catch ZenRowsQuotaExceededException and abort its batch.
                        if (IsQuotaExceeded(response.StatusCode, body))
                        {
                            throw new ZenRowsQuotaExceededException(
                                $"ZenRows account usage limit reached (HTTP 402, code=AUTH004) on attempt {attempt}.");
                        }

                        if (response.IsSuccessStatusCode)
                            return (true, body, response.StatusCode, contentType);

                        bool isTransient = response.StatusCode == HttpStatusCode.TooManyRequests
                            || (int)response.StatusCode >= 500;

                        if (!isTransient || attempt == maxAttempts)
                            return (false, body, response.StatusCode, contentType);

                        logger.LogWarning("ZenRows request failed with {status} on attempt {attempt}/{max}. Retrying...",
                            response.StatusCode, attempt, maxAttempts);
                    }
                    catch (ZenRowsQuotaExceededException)
                    {
                        // Never retried and never swallowed - propagate straight out of
                        // GetWithRetryAsync (past the outer try/finally below, which still
                        // releases the concurrency semaphore) to the caller.
                        throw;
                    }
                    catch (Exception ex) when (attempt < maxAttempts)
                    {
                        LogExceptionDiagnostics(ex, logger, attempt, maxAttempts, willRetry: true);
                    }
                    catch (Exception ex)
                    {
                        LogExceptionDiagnostics(ex, logger, attempt, maxAttempts, willRetry: false);
                        return (false, null, null, null);
                    }

                    // Backoff delay happens WHILE we still hold the semaphore slot on purpose:
                    // this naturally throttles retries too, instead of letting a failing
                    // request's retries pile up extra concurrent load on ZenRows.
                    int delaySeconds = (int)Math.Pow(2, attempt);
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
                }

                return (false, null, null, null);
            }
            finally
            {
                _concurrencyLimiter.Release();
            }
        }

        // Detects ZenRows' own "account usage limit reached" response: HTTP 402 whose JSON body
        // carries "code": "AUTH004". Only matches on the exact documented shape so we don't
        // accidentally treat some other unrelated 402 (if ZenRows ever adds one) as quota
        // exhaustion.
        private static bool IsQuotaExceeded(HttpStatusCode statusCode, string? body)
        {
            if (statusCode != HttpStatusCode.PaymentRequired) return false;
            if (string.IsNullOrWhiteSpace(body)) return false;

            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("code", out var codeVal) &&
                    codeVal.ValueKind == JsonValueKind.String)
                {
                    return string.Equals(codeVal.GetString(), "AUTH004", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (JsonException)
            {
                // Body wasn't valid JSON - can't confirm AUTH004, so don't treat this as quota
                // exhaustion. It'll fall through to the normal transient/non-transient handling.
            }

            return false;
        }

        private static void LogRequestHeaders(HttpRequestMessage request, ILogger logger, int attempt)
        {
            var lines = request.Headers
                .Select(h => $"{h.Key}: {string.Join(", ", h.Value)}")
                .ToList();

            logger.LogInformation(
                "ZenRows outgoing request headers (attempt {attempt}):\n{headers}",
                attempt, lines.Count > 0 ? string.Join("\n", lines) : "(no custom request headers)");
        }

        private static void LogResponseDiagnostics(HttpResponseMessage response, string body, string? contentType, ILogger logger, int attempt)
        {
            var responseHeaderLines = response.Headers
                .Select(h => $"{h.Key}: {string.Join(", ", h.Value)}")
                .ToList();
            var contentHeaderLines = response.Content.Headers
                .Select(h => $"{h.Key}: {string.Join(", ", h.Value)}")
                .ToList();

            string truncatedBody = Truncate(body ?? string.Empty, 5000);

            logger.LogInformation(
                "ZenRows response (attempt {attempt}):\n" +
                "StatusCode: {statusInt} ({status})\n" +
                "ReasonPhrase: {reason}\n" +
                "Response Headers:\n{responseHeaders}\n" +
                "Content Headers:\n{contentHeaders}\n" +
                "Body ({bodyLength} chars total, showing {shownLength}):\n{body}",
                attempt,
                (int)response.StatusCode, response.StatusCode,
                response.ReasonPhrase ?? "(none)",
                responseHeaderLines.Count > 0 ? string.Join("\n", responseHeaderLines) : "(none)",
                contentHeaderLines.Count > 0 ? string.Join("\n", contentHeaderLines) : "(none)",
                body?.Length ?? 0, truncatedBody.Length,
                truncatedBody);

            if (!string.IsNullOrEmpty(contentType) && contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "ZenRows response Content-Type is JSON ({contentType}) — this usually means ZenRows itself " +
                    "returned an error/status payload instead of the target page. Full JSON body:\n{body}",
                    contentType, body);

                try
                {
                    using var jsonDoc = JsonDocument.Parse(body ?? "{}");
                    var root = jsonDoc.RootElement;

                    string ReadField(string name) =>
                        root.TryGetProperty(name, out var val) ? val.ToString() : "(not present)";

                    logger.LogWarning(
                        "ZenRows JSON error fields -> error: {error} | message: {message} | code: {code} | status: {statusField}",
                        ReadField("error"), ReadField("message"), ReadField("code"), ReadField("status"));
                }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "Content-Type was JSON but the body failed to parse as JSON.");
                }
            }
        }

        private static void LogExceptionDiagnostics(Exception ex, ILogger logger, int attempt, int maxAttempts, bool willRetry)
        {
            logger.LogError(
                "ZenRows request threw an exception on attempt {attempt}/{max} (willRetry={willRetry}).\n" +
                "Message: {message}\n" +
                "StackTrace:\n{stackTrace}\n" +
                "InnerException: {innerException}",
                attempt, maxAttempts, willRetry,
                ex.Message,
                ex.StackTrace ?? "(none)",
                ex.InnerException != null
                    ? $"{ex.InnerException.GetType().Name}: {ex.InnerException.Message}\n{ex.InnerException.StackTrace}"
                    : "(none)");
        }

        public static Task RandomDelayAsync(int minMs = 2000, int maxMs = 4000)
        {
            int delay = Random.Shared.Next(minMs, maxMs);
            return Task.Delay(delay);
        }

        public static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "...";
    }
}