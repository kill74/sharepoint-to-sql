using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging;

namespace SPO2SQL.Configuration;

public record ApplicationOptions : IValidatableObject
{
    public const string SectionName = "Application";

    [Required]
    public string Name { get; init; } = "SharePoint Sync Tool";

    [Required]
    public string Version { get; init; } = "2.2.0";

    [EnumDataType(typeof(LogLevel), ErrorMessage = "LogLevel must be a defined log level.")]
    public LogLevel LogLevel { get; init; } = LogLevel.Information;

    public bool EnableMetrics { get; init; } = true;

    /// <summary>
    /// Export telemetry to the console. Intended for local development only;
    /// in production leave this off and set OTEL_EXPORTER_OTLP_ENDPOINT (or
    /// disable metrics) so stdout stays reserved for logs.
    /// </summary>
    public bool EnableConsoleTelemetry { get; init; }

    /// <summary>Publish distributed traces (independent of metrics).</summary>
    public bool EnableTracing { get; init; } = true;

    /// <summary>Emit logs as single-line JSON (for log shippers/aggregators) instead of text.</summary>
    public bool JsonConsoleLogging { get; init; }

    /// <summary>
    /// Graceful shutdown budget. SharePoint page requests are only cooperatively
    /// cancellable, so the default host timeout (5s) is too small to roll back
    /// an in-flight list cleanly.
    /// </summary>
    [Range(5, 3600, ErrorMessage = "Shutdown timeout must be between 5 and 3600 seconds")]
    public int ShutdownTimeoutSeconds { get; init; } = 300;

    public bool EnableHealthChecks { get; init; } = true;

    public string Environment { get; init; } = "Production";

    public bool DailyMode { get; init; } = true;

    /// <summary>
    /// When true, validate configuration, legacy XML, health checks and list
    /// access, then exit without synchronizing any data. Set with the
    /// <c>--validate-only</c> command-line flag.
    /// </summary>
    public bool ValidateOnly { get; init; }

    /// <summary>
    /// Restricts the run to a single list (matched against the list name or
    /// its site-relative SharePoint path, case-insensitive). Intended for
    /// canary runs against one low-risk list; null/empty synchronizes every
    /// active list. Set with the <c>--list=&lt;name&gt;</c> command-line flag.
    /// </summary>
    public string? ListFilter { get; init; }

    /// <summary>Number of lists that may be synchronized concurrently.</summary>
    [Range(1, 16, ErrorMessage = "MaxParallelLists must be between 1 and 16")]
    public int MaxParallelLists { get; init; } = 8;

    [Required]
    public string LegacyConfigPath { get; init; } = "XmlConfig/UserConfig.xml";

    /// <summary>
    /// Explicit opt-in for legacy username/password (ROPC) SharePoint
    /// authentication. Default false: app-only certificate authentication is
    /// required, because ROPC is blocked by MFA/Conditional Access in most
    /// tenants and cannot be used unattended there.
    /// </summary>
    public bool AllowLegacyAuthentication { get; init; }

    /// <summary>
    /// Optional webhook URL (Teams/Slack/PagerDuty/generic JSON receiver) that
    /// receives a POST on any non-zero run outcome with exit code, application
    /// name and the truncated error message. Empty = alerts disabled.
    /// </summary>
    public string? AlertWebhookUrl { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // Null/empty means alerts disabled and is valid; a configured value
        // must be an absolute HTTPS URL (plain HTTP only for loopback
        // receivers, since payloads travel off-box). ([Url] alone would
        // reject "".)
        if (!string.IsNullOrWhiteSpace(AlertWebhookUrl) &&
            (!Uri.TryCreate(AlertWebhookUrl, UriKind.Absolute, out Uri? uri) ||
             !(uri.Scheme == Uri.UriSchemeHttps ||
               (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))))
        {
            yield return new ValidationResult(
                "Alert webhook URL must be an absolute https URL (http allowed only for loopback) or empty to disable alerts.",
                [nameof(AlertWebhookUrl)]);
        }
    }
}
