using FluentAssertions;
using SPO2SQL.SharePoint;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class RetryPolicyTests
{
    [Fact]
    public async Task ExecuteWithRetryAsync_SucceedsOnRetry_ReturnsResult()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 100);
        var attempts = 0;

        var result = await policy.ExecuteWithRetryAsync(async () =>
        {
            attempts++;
            await Task.Yield();
            if (attempts < 3)
            {
                throw new TimeoutException("Simulated transient error");
            }

            return 42;
        }, CancellationToken.None);

        result.Should().Be(42);
        attempts.Should().Be(3);
    }

    [Fact]
    public async Task ExecuteWithRetryAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var policy = new RetryPolicy(maxRetries: 3, initialDelayMs: 100);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await policy.ExecuteWithRetryAsync(
            () => Task.FromResult(1),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]
    [InlineData(System.Net.HttpStatusCode.RequestTimeout)]
    [InlineData(System.Net.HttpStatusCode.GatewayTimeout)]
    public void IsTransientError_WithTransientHttpStatus_ReturnsTrue(System.Net.HttpStatusCode status)
    {
        var result = RetryPolicy.IsTransientError(new HttpRequestException("transient", null, status));

        result.Should().BeTrue();
    }

    [Fact]
    public void IsTransientError_WithBadRequest_ReturnsFalse()
    {
        var result = RetryPolicy.IsTransientError(
            new HttpRequestException("bad", null, System.Net.HttpStatusCode.BadRequest));

        result.Should().BeFalse();
    }

    [Fact]
    public void IsTransientError_WithRetryExhausted_ReturnsFalse()
    {
        // Already-retried failures must not be retried again by outer layers.
        var ex = new RetryExhaustedException("failed after attempts", new TimeoutException());
        RetryPolicy.IsTransientError(ex).Should().BeFalse();
    }

    [Theory]
    [InlineData(System.Net.WebExceptionStatus.ConnectFailure)]
    [InlineData(System.Net.WebExceptionStatus.NameResolutionFailure)]
    [InlineData(System.Net.WebExceptionStatus.ReceiveFailure)]
    [InlineData(System.Net.WebExceptionStatus.Timeout)]
    public void IsTransientError_WithNoResponseWebException_ReturnsTrue(System.Net.WebExceptionStatus status)
    {
        var ex = new System.Net.WebException("network down", status);

        RetryPolicy.IsTransientError(ex).Should().BeTrue();
    }

    [Fact]
    public void IsTransientError_WithSocketInnerHttpException_ReturnsTrue()
    {
        var ex = new HttpRequestException(
            "dns failed", new System.Net.Sockets.SocketException());

        RetryPolicy.IsTransientError(ex).Should().BeTrue();
    }

    [Fact]
    public void IsTransientError_WithTaskCanceledWrappingTimeout_ReturnsTrue()
    {
        var ex = new TaskCanceledException("timed out", new TimeoutException());

        RetryPolicy.IsTransientError(ex).Should().BeTrue();
    }

    [Fact]
    public void IsTransientError_WithTimeoutException_ReturnsTrue()
    {
        var result = RetryPolicy.IsTransientError(new TimeoutException());

        result.Should().BeTrue();
    }

    [Theory]
    [InlineData(1205)]
    [InlineData(-2)]
    [InlineData(40501)]
    [InlineData(49918)]
    [InlineData(10054)]
    public void IsTransientSqlErrorNumber_TransientNumbers_ReturnsTrue(int number)
    {
        RetryPolicy.IsTransientSqlErrorNumber(number).Should().BeTrue();
    }

    [Theory]
    [InlineData(2628)]
    [InlineData(8152)]
    [InlineData(207)]
    [InlineData(547)]
    public void IsTransientSqlErrorNumber_DataErrors_ReturnsFalse(int number)
    {
        RetryPolicy.IsTransientSqlErrorNumber(number).Should().BeFalse();
    }

    [Theory]
    [InlineData("120", 120)]
    [InlineData(" 30 ", 30)]
    [InlineData("0", 0)]
    public void ParseRetryAfter_WithDeltaSeconds_ReturnsDelay(string header, int expectedSeconds)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        RetryPolicy.ParseRetryAfter(header, now)
            .Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void ParseRetryAfter_WithHttpDate_ReturnsDelayFromNow()
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        string header = now.AddSeconds(90).ToString("r", System.Globalization.CultureInfo.InvariantCulture);

        RetryPolicy.ParseRetryAfter(header, now)
            .Should().Be(TimeSpan.FromSeconds(90));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-5")]
    [InlineData("not-a-date")]
    public void ParseRetryAfter_WithInvalidValues_ReturnsNull(string? header)
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        RetryPolicy.ParseRetryAfter(header, now).Should().BeNull();
    }

    [Fact]
    public void ParseRetryAfter_WithPastHttpDate_ReturnsNull()
    {
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        string header = now.AddSeconds(-90).ToString("r", System.Globalization.CultureInfo.InvariantCulture);

        RetryPolicy.ParseRetryAfter(header, now).Should().BeNull();
    }

    [Fact]
    public void IsTransientError_WithNull_ReturnsFalse()
    {
        var result = RetryPolicy.IsTransientError(null!);

        result.Should().BeFalse();
    }

    [Fact]
    public void CalculateBackoffDelay_AtConfigExtremes_IsCappedAtFiveMinutes()
    {
        var policy = new RetryPolicy(maxRetries: 10, initialDelayMs: 10_000);

        policy.CalculateBackoffDelay(1).Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(300_000);
        policy.CalculateBackoffDelay(10).Should().BeLessThanOrEqualTo(300_000);
    }

    [Fact]
    public void Constructor_WithInvalidMaxRetries_ThrowsArgumentException()
    {
        var act = () => new RetryPolicy(maxRetries: 0);

        act.Should().Throw<ArgumentException>()
           .WithParameterName("maxRetries");
    }

    [Fact]
    public void Constructor_WithInvalidDelay_ThrowsArgumentException()
    {
        var act = () => new RetryPolicy(maxRetries: 3, initialDelayMs: 50);

        act.Should().Throw<ArgumentException>()
           .WithParameterName("initialDelayMs");
    }
}
