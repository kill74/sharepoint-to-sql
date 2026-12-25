using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using SPO2SQL.Configuration;
using SPO2SQL.Logging;
using SPO2SQL.Security;

namespace SPO2SQL;

public sealed class Application : BackgroundService
{
    private readonly ILogger<Application> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly SyncExitCode _exitCode;

    private volatile bool _completed;
    private readonly ApplicationOptions _appOptions;
    private readonly SharePointOptions _sharePointOptions;
    private readonly SqlOptions _sqlOptions;
    private readonly AlertNotifier _alertNotifier;
    private readonly IServiceProvider _serviceProvider;

    public Application(
        ILogger<Application> logger,
        ILoggerFactory loggerFactory,
        IHostApplicationLifetime lifetime,
        SyncExitCode exitCode,
        IServiceProvider serviceProvider,
        IOptions<ApplicationOptions> appOptions,
        IOptions<SharePointOptions> sharePointOptions,
        IOptions<SqlOptions> sqlOptions)
    {
        _logger = logger;
        _loggerFactory = loggerFactory;
        _lifetime = lifetime;
        _exitCode = exitCode;
        _serviceProvider = serviceProvider;

        _appOptions = appOptions.Value;
        _sharePointOptions = sharePointOptions.Value;
        _sqlOptions = sqlOptions.Value;
        _alertNotifier = new AlertNotifier(
            new HttpClient(
                new HttpClientHandler { AllowAutoRedirect = false },
                disposeHandler: true)
            { Timeout = Timeout.InfiniteTimeSpan },
            _appOptions.AlertWebhookUrl,
            loggerFactory.CreateLogger<AlertNotifier>());
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        Logger.Configure(_loggerFactory.CreateLogger("SPO2SQL"));

        if (_logger.IsEnabled(LogLevel.Information))
        {
            // Single version source: Directory.Build.props (assembly
            // informational version). The Application:Version option remains
            // as a fallback for unconventional builds.
            string version = typeof(Application).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? _appOptions.Version;
            _logger.LogInformation("═══════════════════════════════════════════════════════════");
            _logger.LogInformation("  {AppName} v{Version}", _appOptions.Name, version);
            _logger.LogInformation("═══════════════════════════════════════════════════════════");
        }

        LogConfigurationSummary();

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("{AppName} stopping gracefully...", _appOptions.Name);
        }

        // Flush telemetry while the providers are still alive (host disposal
        // happens later): this short-lived process may exit before the
        // periodic exporter's next tick.
        FlushTelemetry();

        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // Judge completion only after ExecuteAsync has actually finished:
        // checking before the wait races a sync that is committing right as
        // shutdown is requested and would stamp exit 1 on a success.
        if (!_completed)
        {
            _exitCode.Fail();
        }

        _alertNotifier.Dispose();
    }

    /// <summary>Posts the failure webhook (best-effort; see <see cref="AlertNotifier"/>).</summary>
    private Task NotifyFailureAsync(int exitCode, string message, CancellationToken cancellationToken) =>
        _alertNotifier.NotifyFailureAsync(exitCode, _appOptions.Name, message, cancellationToken);

    private void FlushTelemetry()
    {
        try
        {
            _serviceProvider.GetService<TracerProvider>()?.ForceFlush(5000);
            _serviceProvider.GetService<MeterProvider>()?.ForceFlush(5000);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to flush telemetry on shutdown.");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _logger.LogInformation("Starting SharePoint to SQL synchronization...");

            SyncSettings settings = BuildSyncSettings();

            if (ValidateAuthenticationMode(settings.HasAppOnlyAuth, _appOptions.AllowLegacyAuthentication)
                is string authError)
            {
                throw new StartupConfigurationException(authError);
            }

            ConfigureLegacyBridge(settings);

            if (!settings.HasAppOnlyAuth)
            {
                _logger.LogWarning(
                    "Using legacy username/password authentication (explicitly allowed by " +
                    "Application:AllowLegacyAuthentication). Configure TenantId, ClientId and " +
                    "CertificatePath for app-only authentication, which is required by MFA/Azure AD " +
                    "Conditional Access policies.");
            }
            else
            {
                await LogCertificateExpiryWarningAsync(settings).ConfigureAwait(false);
            }

            // Encryption policy is unconditional — it must not depend on
            // whether connectivity health checks happen to be enabled.
            ValidateSqlEncryption();

            if (_sharePointOptions.TimeoutSeconds > _appOptions.ShutdownTimeoutSeconds)
            {
                _logger.LogWarning(
                    "SharePoint:TimeoutSeconds ({CsomTimeout}s) exceeds Application:ShutdownTimeoutSeconds ({ShutdownTimeout}s); " +
                    "in-flight CSOM requests cannot be cancelled and may be killed at shutdown (their transactions roll back).",
                    _sharePointOptions.TimeoutSeconds,
                    _appOptions.ShutdownTimeoutSeconds);
            }

            // One SPOUser for health checks, validation and the sync itself:
            // its token cache (and certificate parse) is shared across all
            // three phases instead of paying an Entra POST per phase.
            using var spoUser = SPOUserFactory.Create(settings);

            if (_appOptions.EnableHealthChecks)
            {
                await PerformHealthChecksAsync(settings, spoUser, stoppingToken).ConfigureAwait(false);
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Sync configuration: DailyMode={DailyMode}, BatchSize={BatchSize}, Auth={AuthMode}, Metrics={EnableMetrics}",
                    _appOptions.DailyMode,
                    settings.BatchSize,
                    settings.HasAppOnlyAuth ? "app-only" : "username/password",
                    settings.EnableMetrics);
            }

            if (_appOptions.ValidateOnly)
            {
                await ValidateConfiguredListsAsync(settings, spoUser, stoppingToken).ConfigureAwait(false);
                _completed = true;
                _logger.LogInformation("Validation-only mode completed successfully; no data was synchronized.");
                return;
            }

            // Interactive progress only: redirected output (schedulers,
            // journals, pipes) and JSON logging get the plain log stream.
            TerminalProgress? terminalProgress =
                !_appOptions.JsonConsoleLogging && !Console.IsOutputRedirected
                    ? new TerminalProgress()
                    : null;
            try
            {
                await RefreshSQLLists.SPOtoSQLUpdateAsync(
                    settings: settings,
                    daily: _appOptions.DailyMode,
                    listFilter: _appOptions.ListFilter,
                    progress: terminalProgress,
                    sharedUser: spoUser,
                    cancellationToken: stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                terminalProgress?.Complete();
                terminalProgress?.Dispose();
            }

            _completed = true;
            _logger.LogInformation("SharePoint to SQL synchronization completed successfully");
        }
        catch (SyncPartialFailureException ex)
        {
            _exitCode.Fail(SyncExitCode.PartialFailure);
            _logger.LogError(
                ex,
                "Synchronization partially failed: {Failed} of {Total} list(s) failed. Successful lists are committed; fix the failing list(s) and re-run.",
                ex.FailedLists,
                ex.TotalLists);
            await NotifyFailureAsync(SyncExitCode.PartialFailure, ex.Message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SPO2SQL.SqlServer.SyncLockHeldException ex)
        {
            _exitCode.Fail(SyncExitCode.AlreadyRunning);
            _logger.LogWarning(
                "Another SPO2SQL run is already syncing: {Message}", ex.Message);
            await NotifyFailureAsync(SyncExitCode.AlreadyRunning, ex.Message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (StartupConfigurationException ex)
        {
            _exitCode.Fail(SyncExitCode.ConfigurationFailure);
            _logger.LogError(ex, "Startup configuration is invalid: {Message}", ex.Message);
            await NotifyFailureAsync(SyncExitCode.ConfigurationFailure, ex.Message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (HealthCheckFailedException ex)
        {
            _exitCode.Fail(SyncExitCode.HealthCheckFailure);
            _logger.LogError(ex, "Startup health checks failed: {Message}", ex.Message);
            await NotifyFailureAsync(SyncExitCode.HealthCheckFailure, ex.Message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _exitCode.Fail();
            _logger.LogWarning("SharePoint to SQL synchronization was cancelled.");
            await NotifyFailureAsync(
                SyncExitCode.GenericFailure,
                "SharePoint to SQL synchronization was cancelled.", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _exitCode.Fail();
            _logger.LogError(ex, "Application failed with error: {Message}", ex.Message);
            await NotifyFailureAsync(SyncExitCode.GenericFailure, ex.Message, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _lifetime.StopApplication();
        }
    }

    private sealed class StartupConfigurationException(string message, Exception? innerException = null)
        : InvalidOperationException(message, innerException);

    private sealed class HealthCheckFailedException(string message)
        : InvalidOperationException(message);

    /// <summary>
    /// Returns an error message when the configured authentication mode is not
    /// permitted, or null when it is. App-only (certificate) authentication is
    /// always permitted; legacy username/password requires the explicit
    /// <c>Application:AllowLegacyAuthentication</c> opt-in.
    /// </summary>
    public static string? ValidateAuthenticationMode(bool hasAppOnlyAuth, bool allowLegacyAuthentication) =>
        !hasAppOnlyAuth && !allowLegacyAuthentication
            ? "Legacy username/password authentication is disabled. Configure app-only " +
              "authentication (SharePoint:TenantId, SharePoint:ClientId, SharePoint:CertificatePath) " +
              "or set Application:AllowLegacyAuthentication=true to opt in explicitly."
            : null;

    /// <summary>
    /// Returns an error when a list filter is configured but empty/whitespace
    /// (e.g. a bare <c>--list</c> flag). An empty filter must never silently
    /// widen to "all lists". Null (unset) is valid.
    /// </summary>
    internal static string? ValidateListFilter(string? listFilter) =>
        listFilter != null && string.IsNullOrWhiteSpace(listFilter)
            ? "Application:ListFilter is set but empty; --list requires a list name or SharePoint path."
            : null;

    /// <summary>
    /// Pure mapped-field check used by --validate-only: every mapped source
    /// (non-ignored) must exist on the list and must not be Computed.
    /// <paramref name="fieldTypesByName"/> maps internal name to TypeAsString.
    /// </summary>
    internal static List<string> CheckMappedFields(
        IReadOnlyDictionary<string, XmlConfig.ColumnMapping>? mappings,
        IReadOnlyDictionary<string, string> fieldTypesByName)
    {
        var errors = new List<string>();
        if (mappings == null)
        {
            return errors;
        }

        foreach (var mapping in mappings.Values.Where(m => !m.Ignore))
        {
            if (!fieldTypesByName.TryGetValue(mapping.Source, out string? typeAsString))
            {
                errors.Add($"mapped field '{mapping.Source}' does not exist on the list");
            }
            else if (string.Equals(typeAsString, "Computed", StringComparison.Ordinal))
            {
                errors.Add($"mapped field '{mapping.Source}' is Computed and cannot be synced");
            }
        }

        return errors;
    }

    /// <summary>
    /// Pure SQL connection-string policy evaluation over already-read builder
    /// values (encryption enforcement + the passwordless-Entra rule).
    /// Returns an error message, or null when the policy passes.
    /// </summary>
    internal static string? EvaluateConnectionStringPolicy(
        bool encryptionEnabled,
        bool trustsServerCertificate,
        bool integratedSecurity,
        string? userId,
        string? password,
        bool enforceEncryption,
        bool useAzureIdentity) =>
        SPO2SQL.SqlServer.SqlConnectionPolicy.Evaluate(
            encryptionEnabled,
            trustsServerCertificate,
            integratedSecurity,
            userId,
            password,
            enforceEncryption,
            useAzureIdentity);

    internal static bool MatchesListFilter(XmlConfig.ListConfiguration list, string? listFilter) =>
        XmlConfig.ConfigurationReader.MatchesListFilter(list, listFilter);

    private void LogConfigurationSummary()
    {
        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        _logger.LogInformation("Configuration Summary:");
        _logger.LogInformation("  Environment: {Environment}", _appOptions.Environment);
        _logger.LogInformation("  Metrics Enabled: {EnableMetrics}", _appOptions.EnableMetrics);
        _logger.LogInformation("  Health Checks Enabled: {EnableHealthChecks}", _appOptions.EnableHealthChecks);

        _logger.LogInformation("SharePoint Configuration:");
        _logger.LogInformation("  Site URL: {SiteUrl}", _sharePointOptions.SiteUrl);
        _logger.LogInformation(
            "  Username: {Username}",
            string.IsNullOrEmpty(_sharePointOptions.Username) ? "****** (not configured)" : "******");
        _logger.LogInformation("  Password: ****** (hidden)");
        _logger.LogInformation("  Timeout: {TimeoutSeconds}s", _sharePointOptions.TimeoutSeconds);
        _logger.LogInformation("  Max Retries: {MaxRetries}", _sharePointOptions.MaxRetries);
        _logger.LogInformation("  Initial Retry Delay: {InitialRetryDelayMs}ms", _sharePointOptions.InitialRetryDelayMs);

        _logger.LogInformation("SQL Server Configuration:");
        _logger.LogInformation("  Connection String: {ConnectionString}", MaskConnectionString(_sqlOptions.ConnectionString));
        _logger.LogInformation("  Command Timeout: {CommandTimeoutSeconds}s", _sqlOptions.CommandTimeoutSeconds);
        _logger.LogInformation("  Batch Size: {BatchSize}", _sqlOptions.BatchSize);
        _logger.LogInformation("  Enforce Encryption: {EnforceEncryption}", _sqlOptions.EnforceEncryption);

        _logger.LogInformation("═══════════════════════════════════════════════════════════");
    }

    private SyncSettings BuildSyncSettings() => new()
    {
        Username = _sharePointOptions.Username,
        Password = _sharePointOptions.Password,
        SiteUrl = _sharePointOptions.SiteUrl,
        SqlConnectionString = _sqlOptions.ConnectionString,
        TenantId = _sharePointOptions.TenantId,
        ClientId = _sharePointOptions.ClientId,
        CertificatePath = _sharePointOptions.CertificatePath is string certPath
            ? SharePointOptions.ResolvePath(certPath)
            : null,
        CertificatePassword = _sharePointOptions.CertificatePassword,
        CommandTimeoutSeconds = _sqlOptions.CommandTimeoutSeconds,
        ApplyCommandTimeoutSeconds = _sqlOptions.ApplyCommandTimeoutSeconds ?? _sqlOptions.CommandTimeoutSeconds,
        UseAzureIdentityForSql = _sqlOptions.UseAzureIdentity,
        EnforceEncryption = _sqlOptions.EnforceEncryption,
        AllowLegacyAuthentication = _appOptions.AllowLegacyAuthentication,
        SoftDeleteRetentionDays = _sqlOptions.SoftDeleteRetentionDays,
        AllowEmptyFullSync = _sqlOptions.AllowEmptyFullSync,
        BatchSize = _sqlOptions.BatchSize,
        SharePointPageSize = _sqlOptions.SharePointPageSize ?? _sqlOptions.BatchSize,
        SqlBulkCopyBatchSize = _sqlOptions.SqlBulkCopyBatchSize ?? _sqlOptions.BatchSize,
        MaxRetries = _sharePointOptions.MaxRetries,
        SharePointTimeoutSeconds = _sharePointOptions.TimeoutSeconds,
        InitialRetryDelayMs = _sharePointOptions.InitialRetryDelayMs,
        EnableMetrics = _appOptions.EnableMetrics,
        MaxParallelLists = _appOptions.MaxParallelLists,
        LegacyConfigPath = _appOptions.LegacyConfigPath
    };

    private void ConfigureLegacyBridge(SyncSettings settings)
    {
        CredentialManager.RegisterFallbackProvider(
            new StaticCredentialProvider(
                settings.Username,
                settings.Password,
                settings.SqlConnectionString));
        XmlConfig.ConfigurationReader.SetSharePointBaseUrl(settings.SiteUrl);

        string configPath = settings.LegacyConfigPath ?? "";
        if (!Path.IsPathRooted(configPath))
        {
            configPath = Path.Combine(AppContext.BaseDirectory, configPath);
        }

        // Fail fast: the legacy XML drives every list/column mapping, so a
        // missing or unparsable file is a startup configuration error, not a
        // mid-run surprise.
        if (!File.Exists(configPath))
        {
            throw new StartupConfigurationException(
                $"Legacy configuration file not found at '{configPath}'. " +
                "Set Application:LegacyConfigPath to the deployed UserConfig.xml.");
        }

        XmlConfig.ConfigurationReader.SetConfigPath(configPath);

        Dictionary<string, XmlConfig.ListConfiguration>? configurations;
        try
        {
            configurations = XmlConfig.ConfigurationReader.GetListConfigurations();
        }
        catch (InvalidOperationException ex)
        {
            throw new StartupConfigurationException(
                $"Legacy configuration '{configPath}' could not be parsed: {ex.Message}", ex);
        }

        if (configurations == null || configurations.Count == 0 ||
            configurations.Values.All(list => list.Ignore))
        {
            throw new StartupConfigurationException(
                $"Legacy configuration '{configPath}' defines no active lists.");
        }

        // Semantic validation (missing paths, duplicate destinations) is a
        // startup configuration error, not a mid-run surprise.
        List<string> validationErrors;
        try
        {
            validationErrors = ConfigurationReader.ValidateListConfigurations(configurations)
                .Concat(ConfigurationReader.ValidateColumnMappings(
                    ConfigurationReader.GetSelectedColumns(), "global SelectColumns"))
                .ToList();
        }
        catch (InvalidOperationException ex)
        {
            throw new StartupConfigurationException(
                $"Legacy configuration '{configPath}' column mappings could not be read: {ex.Message}", ex);
        }
        if (validationErrors.Count > 0)
        {
            throw new StartupConfigurationException(
                $"Legacy configuration '{configPath}' is invalid: " +
                string.Join("; ", validationErrors));
        }

        if (ValidateListFilter(_appOptions.ListFilter) is string listFilterError)
        {
            throw new StartupConfigurationException(listFilterError);
        }

        if (!string.IsNullOrWhiteSpace(_appOptions.ListFilter) &&
            !configurations.Values.Any(list => !list.Ignore && MatchesListFilter(list, _appOptions.ListFilter)))
        {
            throw new StartupConfigurationException(
                $"Application:ListFilter '{_appOptions.ListFilter}' does not match any active list " +
                $"(by name or SharePoint path) in '{configPath}'.");
        }

        var collisions = configurations.Values
            .Where(list => !list.Ignore)
            .GroupBy(list => SQLInteraction.ToPascalCase(list.Name, false), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => string.Join(", ", group.Select(list => list.Name)))
            .ToList();
        if (collisions.Count > 0)
        {
            throw new StartupConfigurationException(
                "List names collide after conversion to SQL table names: " +
                $"{string.Join("; ", collisions)}. Rename the lists in the XML configuration.");
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "Legacy config loaded from: {ConfigPath} ({ActiveLists} active list(s))",
                configPath,
                configurations.Values.Count(list => !list.Ignore));
        }
    }

    private async Task LogCertificateExpiryWarningAsync(SyncSettings settings)
    {
        try
        {
            using var certificate = X509CertificateLoader.LoadPkcs12FromFile(
                settings.CertificatePath ?? string.Empty,
                string.IsNullOrWhiteSpace(settings.CertificatePassword) ? null : settings.CertificatePassword);

            DateTime expiresUtc = certificate.NotAfter.ToUniversalTime();
            if (expiresUtc < DateTime.UtcNow.AddDays(30))
            {
                int daysRemaining = (int)(expiresUtc - DateTime.UtcNow).TotalDays;
                _logger.LogWarning(
                    "App-only certificate expires in {DaysRemaining} day(s) on {ExpiryUtc:yyyy-MM-dd}. Rotate it before then.",
                    daysRemaining,
                    expiresUtc);

                // Expiry is a future outage, not a failed run: alert now
                // (exit code stays 0) while there is still time to rotate.
                await NotifyFailureAsync(
                    exitCode: 0,
                    $"App-only certificate expires in {daysRemaining} day(s) on {expiresUtc:yyyy-MM-dd}. Rotate it before then.",
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Options validation already rejects unloadable certificates; this
            // is a belt-and-braces warning path only.
            _logger.LogWarning(ex, "Could not load app-only certificate to check its expiry.");
        }
    }

    private async Task ValidateConfiguredListsAsync(SyncSettings settings, SPOUser spoUser, CancellationToken cancellationToken)
    {

        var configurations = XmlConfig.ConfigurationReader.GetListConfigurations() ?? [];
        var failures = new List<string>();

        foreach ((string listName, XmlConfig.ListConfiguration listConfig) in configurations
                     .Where(kvp => !kvp.Value.Ignore && MatchesListFilter(kvp.Value, _appOptions.ListFilter)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                // Load real list metadata (this also proves list access):
                // every mapped source field must exist on the list and must
                // not be Computed (computed fields are never synced).
                using var spoList = new SPOList
                {
                    Site = listConfig.SharepointList,
                    SPOUser = spoUser,
                    Name = listName,
                    PageSize = settings.SharePointPageSize,
                    TimeoutSeconds = settings.SharePointTimeoutSeconds,
                    MaxRetries = settings.MaxRetries,
                    InitialRetryDelayMs = settings.InitialRetryDelayMs
                };

                await spoList.LoadListMetadataAsync(cancellationToken).ConfigureAwait(false);

                var fieldTypesByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (Microsoft.SharePoint.Client.Field field in spoList.Fields)
                {
                    fieldTypesByName[field.InternalName] = field.TypeAsString;
                }

                var listFailures = CheckMappedFields(
                    XmlConfig.ConfigurationReader.GetSelectedColumns(listName), fieldTypesByName);

                if (listFailures.Count == 0)
                {
                    if (_logger.IsEnabled(LogLevel.Information))
                    {
                        _logger.LogInformation(
                            "Validation-only: list '{ListName}' is accessible and mapped fields exist.", listName);
                    }
                }
                else
                {
                    failures.AddRange(listFailures.Select(error => $"List '{listName}': {error}"));
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures.Add($"List '{listName}': {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            throw new HealthCheckFailedException(
                "List access validation failed: " + string.Join("; ", failures));
        }
    }

    private async Task PerformHealthChecksAsync(SyncSettings settings, SPOUser spoUser, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Performing startup health checks...");

        try
        {
            var checker = new HealthChecker
            {
                TimeoutSeconds = settings.SharePointTimeoutSeconds,
                UseAzureIdentity = settings.UseAzureIdentityForSql,
                EnforceEncryption = settings.EnforceEncryption
            };

            var result = await checker.PerformHealthCheckAsync(
                spoUser,
                settings.SiteUrl,
                settings.SqlConnectionString,
                cancellationToken).ConfigureAwait(false);

            foreach (string warning in result.Warnings)
            {
                _logger.LogWarning("{HealthMessage}", warning);
            }

            foreach (string error in result.Errors)
            {
                _logger.LogError("{HealthMessage}", error);
            }

            if (!result.IsHealthy)
            {
                throw new HealthCheckFailedException(
                    "Startup health checks failed: " + string.Join("; ", result.Errors));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        _logger.LogInformation("Health checks completed");
    }

    private void ValidateSqlEncryption()
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(_sqlOptions.ConnectionString);
        }
        catch (ArgumentException ex)
        {
            throw new StartupConfigurationException(
                $"SQL connection string is invalid: {ex.Message}", ex);
        }

        // Read values before evaluating: ContainsKey is true for canonical
        // keys even when unset, so presence is tested via property values.
        if (EvaluateConnectionStringPolicy(
                builder.Encrypt,
                builder.TrustServerCertificate,
                builder.IntegratedSecurity,
                builder.UserID,
                builder.Password,
                _sqlOptions.EnforceEncryption,
                _sqlOptions.UseAzureIdentity) is string error)
        {
            throw new StartupConfigurationException(error);
        }
    }

    internal static string MaskConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return "****** (not configured)";
        }

        // Parse with the builder instead of regex-matching the raw string:
        // values may contain '=' or ';' (e.g. a password like "p;Server=q"),
        // which a regex cannot distinguish from real key boundaries, and only
        // the builder's tokenizer knows the difference. Echo the canonical
        // Data Source only — never a raw substring of the connection string.
        try
        {
            // The builder only parses the string to read DataSource for the
            // log mask; no SqlConnection is created or opened here, so the
            // Encrypt=True rule does not apply.
            // codeql[cs/insecure-sql-connection] masking-only parse; no connection is opened
            var builder = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(connectionString);
            string? dataSource = builder.DataSource;
            if (!string.IsNullOrWhiteSpace(dataSource))
            {
                return $"Data Source={dataSource};****** (credentials hidden)";
            }
        }
        catch (ArgumentException)
        {
            // Unparsable: fall through to the generic mask (never echo input).
        }

        return "****** (connection string configured)";
    }
}
