using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.SharePoint.Client;
using SPO2SQL.Logging;

namespace SPO2SQL.SharePoint;

/// <summary>
/// Raised when a <see cref="RetryPolicy"/> exhausts its attempts. Distinct so
/// outer retry layers can tell "already retried to exhaustion" apart from a
/// fresh transient failure instead of multiplying attempts (4x4=16) across
/// nested policies.
/// </summary>
internal sealed class RetryExhaustedException(string message, Exception? innerException)
    : InvalidOperationException(message, innerException);

public class RetryPolicy
{
    private readonly int _maxRetries;
    private readonly int _initialDelayMs;

    public RetryPolicy(int maxRetries = 3, int initialDelayMs = 1000)
    {
        if (maxRetries < 1)
        {
            throw new ArgumentException("Maximum retries must be at least 1.", nameof(maxRetries));
        }

        if (initialDelayMs < 100)
        {
            throw new ArgumentException("Initial delay must be at least 100ms.", nameof(initialDelayMs));
        }

        _maxRetries = maxRetries;
        _initialDelayMs = initialDelayMs;
    }

    /// <summary>
    /// Async variant used by the synchronization pipeline. Delays are cancellation-aware.
    /// </summary>
    public async Task<T> ExecuteWithRetryAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken,
        string operationName = "Unknown")
    {
        ArgumentNullException.ThrowIfNull(operation);

        int attempt = 0;
        while (attempt <= _maxRetries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (attempt > 0)
                {
                    Logger.LogWarning($"Retry attempt {attempt} of {_maxRetries} for operation '{operationName}'");
                }

                return await operation().ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransientError(ex) && attempt <= _maxRetries)
            {
                attempt++;
                if (attempt > _maxRetries)
                {
                    throw new RetryExhaustedException($"Operation '{operationName}' failed after {_maxRetries + 1} attempts.", ex);
                }

                // Honour a Retry-After header from the server (SharePoint
                // throttling) when present; capped at 5 minutes.
                int delayMs = (int)Math.Min(
                    GetRetryAfterDelay(ex)?.TotalMilliseconds ?? CalculateBackoffDelay(attempt),
                    300_000);
                Logger.LogWarning(
                    $"Transient error in '{operationName}': {ex.Message}. " +
                    $"Retrying in {delayMs}ms (attempt {attempt}/{_maxRetries})");

                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }

        // Unreachable in practice (the loop only exits via return or the
        // throw inside catch); satisfies the compiler.
        throw new RetryExhaustedException($"Operation '{operationName}' failed after {_maxRetries + 1} attempts.", null);
    }

    public async Task ExecuteWithRetryAsync(
        Func<Task> operation,
        CancellationToken cancellationToken,
        string operationName = "Unknown")
    {
        ArgumentNullException.ThrowIfNull(operation);

        await ExecuteWithRetryAsync(
            async () =>
            {
                await operation().ConfigureAwait(false);
                return true;
            },
            cancellationToken,
            operationName).ConfigureAwait(false);
    }

    /// <summary>
    /// SQL Server / Azure SQL error numbers that are safe to retry: deadlock
    /// victim (1205), command timeout (-2), Azure transient faults and
    /// network errors. Data errors (truncation, constraint violations,
    /// syntax) are deliberately excluded.
    /// </summary>
    internal static bool IsTransientSqlErrorNumber(int number) => number is
        1205 or -2 or
        40501 or 40613 or 40197 or 10928 or 10929 or
        49918 or 49919 or 49920 or
        10053 or 10054 or 10060;

    public static bool IsTransientError(Exception ex)
    {
        if (ex == null)
        {
            return false;
        }

        if (ex is RetryExhaustedException)
        {
            return false;
        }

        if (ex is SqlException sqlEx)
        {
            return sqlEx.Errors.Cast<SqlError>().Any(error => IsTransientSqlErrorNumber(error.Number));
        }

        // Plain HTTP clients: throttling and
        // gateway statuses are transient by definition. GetRetryAfterDelay
        // only reads WebException headers, so RetryPolicy callers using
        // HttpClient rely on the exponential backoff here.
        if (ex is HttpRequestException httpEx &&
            (httpEx.StatusCode is HttpStatusCode.TooManyRequests
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.RequestTimeout
                or HttpStatusCode.GatewayTimeout ||
             httpEx.StatusCode == null && HasSocketOrIoInner(httpEx)))
        {
            return true;
        }

        if (ex is ServerException serverEx)
        {
            // Deterministic server codes (access denied, version conflict) are
            // deliberately not transient: retrying with the same cached token
            // and context cannot succeed.
            return serverEx.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
                   serverEx.Message.Contains("throttl", StringComparison.OrdinalIgnoreCase) ||
                   serverEx.Message.Contains("service unavailable", StringComparison.OrdinalIgnoreCase);
        }

        if (ex is WebException outerWebEx)
        {
            if (IsWebExceptionTransient(outerWebEx))
            {
                return true;
            }
        }

        if (ex.InnerException is WebException { Response: not null } webEx)
        {
            return IsWebExceptionTransient(webEx);
        }

        if (ex is TimeoutException)
        {
            return true;
        }

        if (ex.InnerException != null)
        {
            return IsTransientError(ex.InnerException);
        }

        return false;
    }

    private static bool IsWebExceptionTransient(WebException webEx)
    {
        var response = webEx.Response as HttpWebResponse;
        if (response != null)
        {
            return response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                   response.StatusCode == HttpStatusCode.GatewayTimeout ||
                   response.StatusCode == HttpStatusCode.RequestTimeout ||
                   (int)response.StatusCode == 429;
        }

        // No response at all: DNS/connect/reset/timeout style failures are the
        // classic transients (TLS/trust failures are deliberately excluded).
        return webEx.Status is WebExceptionStatus.Timeout
            or WebExceptionStatus.ConnectFailure
            or WebExceptionStatus.NameResolutionFailure
            or WebExceptionStatus.ReceiveFailure
            or WebExceptionStatus.ConnectionClosed;
    }

    private static bool HasSocketOrIoInner(Exception ex)
    {
        for (Exception? current = ex.InnerException; current != null; current = current.InnerException)
        {
            if (current is SocketException or IOException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Parses a Retry-After header value (delta-seconds or HTTP-date) into a
    /// delay relative to <paramref name="now"/>. Returns null when the value
    /// is missing, malformed, negative, or already in the past.
    /// </summary>
    internal static TimeSpan? ParseRetryAfter(string? headerValue, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return null;
        }

        string value = headerValue.Trim();

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds))
        {
            return seconds >= 0 ? TimeSpan.FromSeconds(seconds) : null;
        }

        if (DateTimeOffset.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset retryAt))
        {
            TimeSpan delay = retryAt - now;
            return delay > TimeSpan.Zero ? delay : null;
        }

        return null;
    }

    private static TimeSpan? GetRetryAfterDelay(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is WebException webException &&
                webException.Response?.Headers["Retry-After"] is string header)
            {
                return ParseRetryAfter(header, DateTimeOffset.UtcNow);
            }
        }

        return null;
    }

    internal int CalculateBackoffDelay(int attempt)
    {
        int exponentialDelay = _initialDelayMs * (int)Math.Pow(2, attempt - 1);

        int jitter = (int)(exponentialDelay * 0.1 * (Random.Shared.NextDouble() - 0.5) * 2);

        // Cap at the same 5-minute ceiling applied to Retry-After delays:
        // at configuration extremes (10s initial x 2^9) an uncapped delay
        // would sleep for hours.
        return Math.Min(300_000, Math.Max(100, exponentialDelay + jitter));
    }


}
