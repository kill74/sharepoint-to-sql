using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace SPO2SQL.Console.Tests;

public class AlertNotifierTests
{
    private sealed class FakeHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        public string? LastBody { get; private set; }

        public Uri? LastUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastUri = request.RequestUri;
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode);
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("network unreachable");
    }

    private static AlertNotifier CreateNotifier(HttpMessageHandler handler, string? url = "https://hooks.example.test/alert") =>
        new(new HttpClient(handler), url, NullLogger<AlertNotifier>.Instance);

    [Fact]
    public void BuildPayloadJson_ContainsExitCodeAppAndTimestamp()
    {
        string json = AlertNotifier.BuildPayloadJson(
            SyncExitCode.PartialFailure, "SPO2SQL", "list failed",
            new DateTimeOffset(2026, 12, 13, 10, 30, 0, TimeSpan.Zero));

        json.Should().Contain("\"exitCode\":4");
        json.Should().Contain("\"app\":\"SPO2SQL\"");
        json.Should().Contain("list failed");
        json.Should().Contain("2026-12-13T10:30:00");
    }

    [Fact]
    public void BuildPayloadJson_TruncatesLongMessages()
    {
        string json = AlertNotifier.BuildPayloadJson(
            1, "SPO2SQL", new string('x', 5000), DateTimeOffset.UtcNow);

        json.Length.Should().BeLessThan(2100);
    }

    [Fact]
    public async Task NotifyFailure_PostsJsonToWebhook()
    {
        var handler = new FakeHandler(HttpStatusCode.OK);
        AlertNotifier notifier = CreateNotifier(handler);

        await notifier.NotifyFailureAsync(SyncExitCode.HealthCheckFailure, "SPO2SQL", "health failed");

        handler.CallCount.Should().Be(1);
        handler.LastUri!.ToString().Should().Be("https://hooks.example.test/alert");
        handler.LastBody.Should().Contain("\"exitCode\":3");
        handler.LastBody.Should().Contain("health failed");
    }

    [Fact]
    public async Task NotifyFailure_NonSuccessStatus_DoesNotThrow()
    {
        var handler = new FakeHandler(HttpStatusCode.InternalServerError);
        AlertNotifier notifier = CreateNotifier(handler);

        Func<Task> act = () => notifier.NotifyFailureAsync(4, "SPO2SQL", "boom");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task NotifyFailure_TransportError_DoesNotThrow()
    {
        AlertNotifier notifier = CreateNotifier(new ThrowingHandler());

        Func<Task> act = () => notifier.NotifyFailureAsync(4, "SPO2SQL", "boom");

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task NotifyFailure_WithoutUrl_DoesNotCallHandler()
    {
        var handler = new FakeHandler(HttpStatusCode.OK);
        AlertNotifier notifier = CreateNotifier(handler, url: null);

        await notifier.NotifyFailureAsync(4, "SPO2SQL", "boom");

        handler.CallCount.Should().Be(0);
        notifier.IsConfigured.Should().BeFalse();
    }

    [Fact]
    public async Task NotifyFailure_WhitespaceUrl_IsTreatedAsDisabled()
    {
        var handler = new FakeHandler(HttpStatusCode.OK);
        AlertNotifier notifier = CreateNotifier(handler, url: "   ");

        await notifier.NotifyFailureAsync(4, "SPO2SQL", "boom");

        handler.CallCount.Should().Be(0);
        notifier.IsConfigured.Should().BeFalse();
    }

    [Fact]
    public async Task NotifyFailure_PreCancelledToken_DoesNotThrow()
    {
        var handler = new FakeHandler(HttpStatusCode.OK);
        AlertNotifier notifier = CreateNotifier(handler);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Func<Task> act = () => notifier.NotifyFailureAsync(4, "SPO2SQL", "boom", cts.Token);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void BuildPayloadJson_NullArguments_Throw()
    {
        Action act1 = () => AlertNotifier.BuildPayloadJson(1, null!, "boom", DateTimeOffset.UtcNow);
        Action act2 = () => AlertNotifier.BuildPayloadJson(1, "SPO2SQL", null!, DateTimeOffset.UtcNow);

        act1.Should().Throw<ArgumentNullException>();
        act2.Should().Throw<ArgumentNullException>();
    }
}
