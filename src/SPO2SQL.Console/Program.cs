using Microsoft.Extensions.Logging.Abstractions;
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
            try
            {
                return CredentialSetup.Run();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ERROR: credential setup failed: {ex.Message}");
                return SyncExitCode.GenericFailure;
            }
        }

        args = NormalizeArgs(args);

        if (!TryValidateSwitches(args, out string? switchError))
        {
            Console.Error.WriteLine($"ERROR: {switchError}");
            Console.Error.WriteLine("Supported switches: --setup-secrets, --validate-only, --list=<name>, " +
                              "--contentroot=<path>, and --Section:Key=value configuration overrides.");
            await NotifyProgramFailureAsync(args, SyncExitCode.ConfigurationFailure, switchError ?? "Invalid switch.")
                .ConfigureAwait(false);
            return SyncExitCode.ConfigurationFailure;
        }

        SyncExitCode? exitCode = null;
        string? webhookUrl = ResolveWebhookUrl(args);

        try
        {
            ValidateEnvironmentKeys();
            WarnAboutLegacyEnvCredentials();
            var builder = CreateBuilder(args);
            webhookUrl ??= builder.Configuration.GetValue<string>("Application:AlertWebhookUrl");
            var host = builder.Build();

            // RunAsync disposes the host when it completes, so resolve the outcome first.
            exitCode = host.Services.GetRequiredService<SyncExitCode>();

            await host.RunAsync();

            return exitCode.Value;
        }
        catch (FormatException ex)
        {
            // Malformed configuration files (e.g. invalid JSON) surface as
            // FormatException from the configuration loaders.
            await NotifyProgramFailureAsync(args, SyncExitCode.ConfigurationFailure, ex.Message, webhookUrl)
                .ConfigureAwait(false);
            Console.Error.WriteLine($"Configuration validation failed: {ex.Message}");
            return SyncExitCode.ConfigurationFailure;
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("Failed to bind", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("Failed to convert", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("Unknown configuration key", StringComparison.OrdinalIgnoreCase))
        {
            // Configuration binder conversion failures are configuration
            // errors (exit 2), not generic host failures with stack traces.
            await NotifyProgramFailureAsync(args, SyncExitCode.ConfigurationFailure, ex.Message, webhookUrl)
                .ConfigureAwait(false);
            Console.Error.WriteLine($"Configuration validation failed: {ex.Message}");
            return SyncExitCode.ConfigurationFailure;
        }
        catch (OptionsValidationException ex)
        {
            await NotifyProgramFailureAsync(args, SyncExitCode.ConfigurationFailure, string.Join("; ", ex.Failures), webhookUrl)
                .ConfigureAwait(false);
            Console.Error.WriteLine("Configuration validation failed:");
            foreach (var failure in ex.Failures)
            {
                Console.Error.WriteLine($"  - {failure}");
            }

            return SyncExitCode.ConfigurationFailure;
        }
        catch (Exception ex) when (
            ex.Message.Contains("Failed to load configuration", StringComparison.OrdinalIgnoreCase))
        {
            // Configuration file load failures (malformed JSON etc.) are
            // configuration errors (exit 2), whatever the wrapper type.
            await NotifyProgramFailureAsync(args, SyncExitCode.ConfigurationFailure, ex.Message, webhookUrl)
                .ConfigureAwait(false);
            Console.Error.WriteLine($"Configuration validation failed: {ex.Message}");
            return SyncExitCode.ConfigurationFailure;
        }
        catch (Exception ex)
        {
            // Preserve a more specific first-wins code (2/3/4/5) already
            // recorded by Application if shutdown/logging itself threw.
            int code = exitCode is { Value: > 0 } ? exitCode.Value : SyncExitCode.GenericFailure;
            await NotifyProgramFailureAsync(args, code, ex.Message, webhookUrl).ConfigureAwait(false);
            Console.Error.WriteLine($"Fatal error: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            return code;
        }
    }

    /// <summary>
    /// Best-effort failure webhook for failures that happen before the
    /// Application service exists (switch/binder/options errors). The URL is
    /// resolved from CLI args or the SPO2SQL_-prefixed environment variable
    /// (or the built configuration when available). Never throws.
    /// </summary>
    private static async Task NotifyProgramFailureAsync(
        string[] args, int exitCode, string message, string? webhookUrl = null)
    {
        string? url = webhookUrl ?? ResolveWebhookUrl(args);
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        using var notifier = new AlertNotifier(
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            },
            url,
            NullLogger<AlertNotifier>.Instance);
        await notifier.NotifyFailureAsync(exitCode, "SPO2SQL", message, CancellationToken.None)
            .ConfigureAwait(false);
    }

    private static string? ResolveWebhookUrl(string[] args)
    {
        string? fromEnv = Environment.GetEnvironmentVariable("SPO2SQL_Application__AlertWebhookUrl");
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            return fromEnv;
        }

        foreach (string arg in args)
        {
            if (arg.StartsWith("--Application:AlertWebhookUrl=", StringComparison.OrdinalIgnoreCase))
            {
                return arg["--Application:AlertWebhookUrl=".Length..];
            }
        }

        return null;
    }

    /// <summary>
    /// Rejects SPO2SQL_-prefixed environment variables whose section/key is
    /// not a known option. Unknown keys are otherwise silently inert — a
    /// typo would run with defaults (wrong mode/batch) and exit 0.
    /// </summary>
    private static void ValidateEnvironmentKeys()
    {
        var failures = new List<string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string key ||
                !key.StartsWith("SPO2SQL_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string remainder = key["SPO2SQL_".Length..];
            string[] parts = remainder.Split("__", StringSplitOptions.None);
            if (parts.Length < 2)
            {
                continue; // single-segment names are not option bindings
            }

            string section = parts[0];
            string optionKey = string.Join(':', parts.Skip(1));
            if (!IsKnownConfigKey(section, optionKey, out string displayKey))
            {
                failures.Add($"Unknown configuration key '{displayKey}' (from environment variable '{key}').");
            }
        }

        if (failures.Count > 0)
        {
            throw new OptionsValidationException("Environment", typeof(Program), failures);
        }
    }

    /// <summary>
    /// The legacy SPO_USERNAME/SPO_PASSWORD/SQL_CONNECTION_STRING environment
    /// variables are consumed by Core's EnvCredentialProvider fallback chain,
    /// which only engages when the primary configuration supplies no
    /// connection string. Setting SQL_CONNECTION_STRING alone is silently
    /// inert there (the provider requires both SPO vars); warn so operators
    /// are not misled, and point at the documented SPO2SQL_ config keys.
    /// </summary>
    private static void WarnAboutLegacyEnvCredentials()
    {
        string? legacyConn = Environment.GetEnvironmentVariable("SQL_CONNECTION_STRING");
        if (string.IsNullOrWhiteSpace(legacyConn))
        {
            return;
        }

        // Only warn when the legacy chain would actually be consulted: with
        // app-only auth or a configured connection string elsewhere, the
        // legacy provider never runs and the variable is irrelevant.
        bool legacySpCredentialsSet =
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SPO_USERNAME")) &&
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SPO_PASSWORD"));

        if (legacySpCredentialsSet)
        {
            return;
        }

        Console.Error.WriteLine(
            "WARNING: SQL_CONNECTION_STRING is set but will be ignored unless SPO_USERNAME and " +
            "SPO_PASSWORD are also set (legacy credential chain). Prefer the documented " +
            "SPO2SQL_Sql__ConnectionString configuration key instead.");
    }

    /// <summary>Rejects unknown keys in the Application/SharePoint/Sql configuration sections.</summary>
    private static void ValidateKnownConfigurationKeys(Microsoft.Extensions.Configuration.ConfigurationManager configuration)
    {
        var failures = new List<string>();
        foreach (string sectionName in new[]
                 {
                     ApplicationOptions.SectionName,
                     SharePointOptions.SectionName,
                     SqlOptions.SectionName
                 })
        {
            foreach (var child in configuration.GetSection(sectionName).GetChildren())
            {
                if (!IsKnownConfigKey(sectionName, child.Key, out string displayKey) ||
                    child.GetChildren().Any())
                {
                    failures.Add($"Unknown configuration key '{displayKey}'.");
                }
            }
        }

        if (failures.Count > 0)
        {
            throw new OptionsValidationException("Configuration", typeof(Program), failures);
        }
    }

    private static readonly Dictionary<string, HashSet<string>> s_knownOptionKeys = BuildKnownOptionKeys();

    private static Dictionary<string, HashSet<string>> BuildKnownOptionKeys()
    {
        static HashSet<string> PropertyNames(Type type) =>
            new(type.GetProperties().Select(property => property.Name), StringComparer.OrdinalIgnoreCase);

        return new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            [ApplicationOptions.SectionName] = PropertyNames(typeof(ApplicationOptions)),
            [SharePointOptions.SectionName] = PropertyNames(typeof(SharePointOptions)),
            [SqlOptions.SectionName] = PropertyNames(typeof(SqlOptions))
        };
    }

    internal static bool IsKnownConfigKey(string section, string key, out string displayKey)
    {
        displayKey = $"{section}:{key}";
        return s_knownOptionKeys.TryGetValue(section, out HashSet<string>? keys) && keys.Contains(key);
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
                string value = a["--validate-only=".Length..];
                if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
                {
                    normalized.Add("--Application:ValidateOnly=true");
                }
                else if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
                {
                    normalized.Add("--Application:ValidateOnly=false");
                }
                else
                {
                    // Kept verbatim so TryValidateSwitches rejects it
                    // (fail closed instead of coercing garbage to true).
                    normalized.Add(a);
                }

                continue;
            }

            // --setup-secrets was already handled (HasFlag) before
            // normalization; any token reaching here (e.g. =false) is inert
            // and dropped rather than rejected as an unknown switch.
            if (string.Equals(a, "--setup-secrets", StringComparison.OrdinalIgnoreCase) ||
                a.StartsWith("--setup-secrets=", StringComparison.OrdinalIgnoreCase))
            {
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
    internal static bool TryValidateSwitches(string[] args, out string? error)
    {
        var seenSafetyValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            if (!arg.StartsWith("--", StringComparison.Ordinal) || arg.Length <= 2)
            {
                error = $"Unexpected argument '{arg}'. Switches must use '--' (e.g. --validate-only).";
                return false;
            }

            string namePart = arg[2..];
            int equals = namePart.IndexOf('=');
            string key = equals >= 0 ? namePart[..equals] : namePart;

            // A bare switch (no '=') takes its value from the next argument
            // (--Key value form). Fail closed when no value actually follows:
            // the command-line binder treats a valueless known key as absent,
            // so a trailing --Application:ValidateOnly would silently run a
            // real sync instead of the intended validate-only.
            bool requiresValue = equals < 0;
            if (requiresValue &&
                (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)))
            {
                error = $"Switch '--{key}' requires a value (e.g. --{key}=value or --{key} value).";
                return false;
            }

            // HostApplicationBuilderSettings-supported bare switches.
            if (string.Equals(key, "contentroot", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "environment", StringComparison.OrdinalIgnoreCase))
            {
                if (requiresValue)
                {
                    i++; // consume the value argument
                }

                continue;
            }

            if (!key.Contains(':'))
            {
                error = $"Unknown switch '--{key}'.";
                return false;
            }

            string[] parts = key.Split(':');
            string displayKey = key;
            bool known = parts.Length == 2 && IsKnownConfigKey(parts[0], parts[1], out displayKey);
            if (!known)
            {
                error = $"Unknown configuration key '{displayKey}'.";
                return false;
            }

            if (requiresValue)
            {
                i++; // consume the value argument
            }

            // Conflicting duplicate safety switches (last-wins in the binder)
            // are an operator error: fail closed instead of silently picking
            // one (e.g. --validate-only plus =false must never become a sync).
            if (string.Equals(parts[0], ApplicationOptions.SectionName, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(parts[1], nameof(ApplicationOptions.ValidateOnly), StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(parts[1], nameof(ApplicationOptions.ListFilter), StringComparison.OrdinalIgnoreCase)))
            {
                string value = equals >= 0 ? arg[(equals + 1)..] : string.Empty;
                if (seenSafetyValues.TryGetValue(displayKey, out string? previous) &&
                    !string.Equals(previous, value, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Conflicting values for '--{displayKey}'.";
                    return false;
                }

                seenSafetyValues[displayKey] = value;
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

        ValidateKnownConfigurationKeys(builder.Configuration);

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
