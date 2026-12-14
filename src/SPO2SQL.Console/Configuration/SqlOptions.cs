using System.ComponentModel.DataAnnotations;

namespace SPO2SQL.Configuration;

public record SqlOptions
{
    public const string SectionName = "Sql";

    [Required(ErrorMessage = "SQL connection string is required")]
    [MinLength(10, ErrorMessage = "SQL connection string appears to be invalid")]
    public string ConnectionString { get; init; } = string.Empty;

    [Range(10, 3600, ErrorMessage = "Command timeout must be between 10 and 3600 seconds")]
    public int CommandTimeoutSeconds { get; init; } = 300;

    [Range(10, 1000, ErrorMessage = "Batch size must be between 10 and 1000")]
    public int BatchSize { get; init; } = 500;

    /// <summary>
    /// Items requested per SharePoint page. Independent of the SQL bulk-copy
    /// batch size because the two want different values (fewer CSOM round
    /// trips vs. fewer bulk-copy flushes). Falls back to BatchSize when unset.
    /// </summary>
    [Range(10, 2000, ErrorMessage = "SharePoint page size must be between 10 and 2000")]
    public int? SharePointPageSize { get; init; }

    /// <summary>Rows per SQL bulk-copy batch. Falls back to BatchSize when unset.</summary>
    [Range(10, 10000, ErrorMessage = "SQL bulk copy batch size must be between 10 and 10000")]
    public int? SqlBulkCopyBatchSize { get; init; }

    public bool EnforceEncryption { get; init; } = true;

    /// <summary>
    /// Days to keep soft-deleted rows before hard-deleting them during a
    /// successful apply. 0 (default) disables retention entirely.
    /// </summary>
    [Range(0, 3650, ErrorMessage = "Soft-delete retention must be between 0 and 3650 days")]
    public int SoftDeleteRetentionDays { get; init; }

    /// <summary>
    /// Allow a full sync that read 0 items to soft-delete every active row in
    /// the target. Default false: an empty read on a non-empty target aborts
    /// the apply instead (protects against truncated reads).
    /// </summary>
    public bool AllowEmptyFullSync { get; init; }

    /// <summary>
    /// Authenticate to SQL Server with Microsoft Entra ID via
    /// DefaultAzureCredential (managed identity / workload identity / Azure CLI)
    /// instead of a password in the connection string. When true, any
    /// User ID/Password keys in the connection string are rejected at startup.
    /// </summary>
    public bool UseAzureIdentity { get; init; }

    /// <summary>
    /// Optional longer timeout for the transactional apply commands (staging
    /// index, upsert, soft-delete) over very large batches. Falls back to
    /// CommandTimeoutSeconds when unset.
    /// </summary>
    [Range(10, 3600, ErrorMessage = "Apply command timeout must be between 10 and 3600 seconds")]
    public int? ApplyCommandTimeoutSeconds { get; init; }

    public override string ToString() =>
        $"SqlOptions {{ ConnectionString = ***, CommandTimeoutSeconds = {CommandTimeoutSeconds}, BatchSize = {BatchSize} }}";
}
