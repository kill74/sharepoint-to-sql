namespace SPO2SQL.Configuration;

/// <summary>
/// Immutable snapshot of the settings needed by the synchronization layer.
/// The console host maps its validated options into this record once, at startup,
/// so the core never has to reach back into global configuration state.
/// </summary>
public sealed record SyncSettings
{
    public string Username { get; init; } = string.Empty;

    public string Password { get; init; } = string.Empty;

    public required string SiteUrl { get; init; }

    public required string SqlConnectionString { get; init; }

    public string? TenantId { get; init; }

    public string? ClientId { get; init; }

    public string? CertificatePath { get; init; }

    public string? CertificatePassword { get; init; }

    public int CommandTimeoutSeconds { get; init; } = 300;

    /// <summary>Days to keep soft-deleted rows before hard deletion. 0 disables retention.</summary>
    public int SoftDeleteRetentionDays { get; init; }

    /// <summary>Allow a zero-item full sync to soft-delete a non-empty target.</summary>
    public bool AllowEmptyFullSync { get; init; }

    /// <summary>Authenticate to SQL with Entra ID (DefaultAzureCredential) instead of a connection-string password.</summary>
    public bool UseAzureIdentityForSql { get; init; }

    /// <summary>Require Encrypt=true / TrustServerCertificate=false on every SQL connection (factory-enforced).</summary>
    public bool EnforceEncryption { get; init; } = true;

    /// <summary>Explicit opt-in for legacy username/password SharePoint authentication (factory-enforced).</summary>
    public bool AllowLegacyAuthentication { get; init; }

    /// <summary>Timeout for transactional apply commands; resolved by the host (falls back to CommandTimeoutSeconds).</summary>
    public int ApplyCommandTimeoutSeconds { get; init; } = 300;

    public int BatchSize { get; init; } = 500;

    /// <summary>Items requested per SharePoint page (fallback already resolved by the host).</summary>
    public int SharePointPageSize { get; init; } = 500;

    /// <summary>Rows sent per SQL bulk-copy batch (fallback already resolved by the host).</summary>
    public int SqlBulkCopyBatchSize { get; init; } = 500;

    public int MaxRetries { get; init; } = 3;

    public int InitialRetryDelayMs { get; init; } = 1000;

    public bool EnableMetrics { get; init; }

    public int MaxParallelLists { get; init; } = 8;

    /// <summary>SharePoint/CSOM request timeout in seconds (SharePoint:TimeoutSeconds).</summary>
    public int SharePointTimeoutSeconds { get; init; } = 120;

    public string? LegacyConfigPath { get; init; }

    public override string ToString() =>
        $"SyncSettings {{ SiteUrl = {SiteUrl}, SqlConnectionString = ***, Username = ***, Password = ***, " +
        $"TenantId = {TenantId}, ClientId = {ClientId}, CertificatePath = {CertificatePath}, CertificatePassword = *** }}";

    public bool HasAppOnlyAuth =>
        !string.IsNullOrWhiteSpace(TenantId) &&
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(CertificatePath);
}
