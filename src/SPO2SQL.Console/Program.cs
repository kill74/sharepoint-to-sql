using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using SPO2SQL.Configuration;
using SPO2SQL.Telemetry;

namespace SPO2SQL;

internal sealed class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (HasFlag(args, "--setup-secrets"))
        {
            return CredentialSetup.Run();
        }

        args = NormalizeArgs(args);

        if (!TryValidateSwitches(args, out string? switchError))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"ERROR: {switchError}");
            Console.WriteLine("Supported switches: --setup-secrets, --validate-only, --list=<name>, " +
                              "and --Section:Key=value configuration overrides.");
            Console.ResetColor();
            return SyncExitCode.ConfigurationFailure;
        }

        try
        {
            var builder = CreateBuilder(args);
            var host = builder.Build();

            // RunAsync disposes the host when it completes, so resolve the outcome first.
            var exitCode = host.Services.GetRequiredService<SyncExitCode>();

            await host.RunAsync();

            return exitCode.Value;
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("Failed to bind", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("Failed to convert", StringComparison.OrdinalIgnoreCase))
        {
            // Configuration binder conversion failures are configuration
            // errors (exit 2), not generic host failures with stack traces.
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Configuration validation failed: {ex.Message}");
            Console.ResetColor();
            return SyncExitCode.ConfigurationFailure;
        }
        catch (OptionsValidationException ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("Configuration validation failed:");
            foreach (var failure in ex.Failures)
            {
                Console.WriteLine($"  - {failure}");
            }
            Console.ResetColor();
            return SyncExitCode.ConfigurationFailure;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Fatal error: {ex.Message}");
            Console.WriteLine(ex.StackTrace);
            Console.ResetColor();
            return 1;
        }
    }

    // --validate-only is sugar for the Application:ValidateOnly option, which
    // the configuration binder can then read like any other setting.
    // --list=<name> (or --list <name>) likewise maps to
    // Application:ListFilter for single-list canary runs.
    internal static string[] NormalizeArgs(string[] args)
    {
        var normalized = new List<string>(args.Length);
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];

            if (string.Equals(a, "--validate-only", StringComparison.OrdinalIgnoreCase))
            {
                normalized.Add("--Application:ValidateOnly=true");
                continue;
            }

            if (a.StartsWith("--validate-only=", StringComparison.OrdinalIgnoreCase))
            {
                normalized.Add(a.EndsWith("=false", StringComparison.OrdinalIgnoreCase)
                    ? "--Application:ValidateOnly=false"
                    : "--Application:ValidateOnly=true");
                continue;
            }

            if (string.Equals(a, "--list", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    normalized.Add("--Application:ListFilter=");
                }
                else
                {
                    normalized.Add($"--Application:ListFilter={args[++i]}");
                }

                continue;
            }

            if (a.StartsWith("--list=", StringComparison.OrdinalIgnoreCase))
            {
                normalized.Add($"--Application:ListFilter={a["--list=".Length..]}");
                continue;
            }

            normalized.Add(a);
        }

        return normalized.ToArray();
    }

    private static bool HasFlag(string[] args, string name) => args.Any(a =>
        string.Equals(a, name, StringComparison.OrdinalIgnoreCase) ||
        (a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase) &&
         !a.EndsWith("=false", StringComparison.OrdinalIgnoreCase)));

    // Fail closed on unknown switches instead of letting the permissive
    // command-line configuration provider silently absorb them as inert keys
    // (e.g. a mistyped --validate-only must never fall through to a real sync).
    private static bool TryValidateSwitches(string[] args, out string? error)
    {
        foreach (string arg in args)
        {
            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length <= 2)
            {
                continue;
            }

            string namePart = arg[2..];
            int equals = namePart.IndexOf('=');
            string key = equals >= 0 ? namePart[..equals] : namePart;

            // HostApplicationBuilderSettings explicitly supports a bare
            // --contentroot; let it through instead of rejecting it here.
            if (string.Equals(key, "contentroot", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!key.Contains(':'))
            {
                error = $"Unknown switch '--{key}'.";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static HostApplicationBuilder CreateBuilder(string[] args)
    {
        // Defaults (appsettings, environment, command line) come from
        // CreateApplicationBuilder; layer the remaining sources on top so
        // precedence matches the documented order: JSON < user secrets <
        // environment < SPO2SQL_-prefixed environment < command line.
        // Anchor the content root to the application directory so launching
        // by absolute path from any working directory loads the shipped
        // appsettings.json (an explicit --contentroot argument still wins).
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });

        // User secrets are a development convenience only; never let a stale
        // per-user secrets file supply Production settings.
        if (builder.Environment.IsDevelopment())
        {
            builder.Configuration.AddUserSecrets<Program>(optional: true);
        }
        builder.Configuration.AddEnvironmentVariables();
        builder.Configuration.AddEnvironmentVariables(prefix: "SPO2SQL_");
        builder.Configuration.AddCommandLine(args);

        // Graceful shutdown budget: SharePoint page requests are only
        // cooperatively cancellable, so an in-flight list needs real time to
        // roll back instead of the 5s host default.
        builder.Services.Configure<HostOptions>(options =>
        {
            options.ShutdownTimeout = TimeSpan.FromSeconds(
                builder.Configuration.GetValue<int?>("Application:ShutdownTimeoutSeconds") ?? 300);
        });

        ConfigureLogging(builder);

        ConfigureTelemetry(builder);

        builder.Services.AddSingleton<SyncExitCode>();
        builder.Services.AddHostedService<Application>();

        builder.Services.AddOptions<ApplicationOptions>()
            .Bind(builder.Configuration.GetSection(ApplicationOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        builder.Services.AddOptions<SharePointOptions>()
            .Bind(builder.Configuration.GetSection(SharePointOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        builder.Services.AddOptions<SqlOptions>()
            .Bind(builder.Configuration.GetSection(SqlOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        return builder;
    }

    private static void ConfigureLogging(HostApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();

        // JSON for log shippers/aggregators; plain text otherwise. The Debug
        // provider is intentionally not registered: it only writes to an
        // attached debugger and adds noise in service hosts.
        if (builder.Configuration.GetValue<bool>("Application:JsonConsoleLogging"))
        {
            builder.Logging.AddJsonConsole();
        }
        else
        {
            builder.Logging.AddConsole();
        }

        var appOptions = builder.Configuration
            .GetSection(ApplicationOptions.SectionName)
            .Get<ApplicationOptions>();
        if (appOptions != null)
        {
            builder.Logging.SetMinimumLevel(appOptions.LogLevel);
        }
    }

    private static void ConfigureTelemetry(HostApplicationBuilder builder)
    {
        bool enableMetrics = builder.Configuration.GetValue<bool>("Application:EnableMetrics", true);
        bool enableTracing = builder.Configuration.GetValue<bool>("Application:EnableTracing", true);
        if (!enableMetrics && !enableTracing)
        {
            return;
        }

        bool useOtlp = !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"));

        // Console export is for local development only; without an OTLP
        // endpoint (or the explicit opt-in) telemetry is collected in-process
        // but not written to stdout, which belongs to logs.
        bool useConsole = !useOtlp &&
            builder.Configuration.GetValue<bool>("Application:EnableConsoleTelemetry");

        var telemetry = builder.Services.AddOpenTelemetry();

        if (enableMetrics)
        {
            telemetry.WithMetrics(metrics =>
        {
            metrics.AddMeter(SyncMetrics.MeterName);

            if (useOtlp)
            {
                metrics.AddOtlpExporter();
            }
            else if (useConsole)
            {
                metrics.AddConsoleExporter();
            }
        });

        }

        if (enableTracing)
        {
            telemetry.WithTracing(tracing =>
        {
            tracing.AddSource(SyncTracing.SourceName);

            if (useOtlp)
            {
                tracing.AddOtlpExporter();
            }
            else if (useConsole)
            {
                tracing.AddConsoleExporter();
            }
        });
        }
    }
}
