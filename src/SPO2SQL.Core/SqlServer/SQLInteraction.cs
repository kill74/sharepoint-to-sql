using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.SharePoint.Client;
using SPO2SQL.Logging;
using SPO2SQL.SharePoint;
using SPO2SQL.Telemetry;
using SPO2SQL.XmlConfig;

namespace SPO2SQL.SqlServer;

internal sealed class SQLInteraction : IDisposable, IAsyncDisposable
{
    private static readonly HashSet<string> ValidSqlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "[bit]", "[sql_variant]", "[nvarchar](MAX)", "[varbinary](MAX)",
        "[int]", "[float]", "[datetime]", "[uniqueidentifier]",
        "[nvarchar]", "[varchar]", "[nchar]", "[char]",
        "[bigint]", "[smallint]", "[tinyint]", "[decimal]", "[numeric]",
        "[money]", "[smallmoney]", "[real]", "[date]", "[datetime2]",
        "[datetimeoffset]", "[time]", "[text]", "[ntext]", "[image]",
        "[binary]", "[varbinary]", "[xml]"
    };

    /// <summary>
    /// Types whose SQL Server default length/precision would silently truncate or
    /// round data. They are only accepted with an explicit size from the XML.
    /// </summary>
    private static readonly HashSet<string> TypesRequiringParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "[nvarchar]", "[varchar]", "[nchar]", "[char]",
        "[decimal]", "[numeric]", "[binary]", "[varbinary]"
    };

    private static readonly string[] TechnicalColumns =
    [
        SyncColumns.Snapshot,
        SyncColumns.SourceItemId,
        SyncColumns.IsDeleted,
        SyncColumns.DeletedUtc,
        SyncColumns.SyncRunId
    ];

    private SqlSyncStore? _store;
    private (string Column, string Field)[] _batchFields = [];
    private SqlColumn[] _columns = [];
    private bool _readIsComplete;

    public SqlConnection? Connection { get; private set; }

    public SPOList List { get; set; } = null!;

    public string TableName => _store?.TableName ?? string.Empty;

    public Dictionary<string, Field> FNDictionary { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Watermark captured before the SharePoint read. Reusing this value on the next
    /// incremental run ensures items changed while the sync was running are not lost.
    /// </summary>
    public DateTime CurrentTime { get; private set; }

    public bool DailyMode { get; set; }

    /// <summary>Effective run mode ("Full"/"Incremental") once the read shape is known.</summary>
    public string ModeName => !DailyMode || _readIsComplete ? "Full" : "Incremental";
    public int CommandTimeoutSeconds { get; set; } = 300;

    /// <summary>Rows sent to SQL Server per bulk-copy batch.</summary>
    public int BatchSize { get; set; } = 80;

    /// <summary>
    /// The validated SQL connection string (from SyncSettings). This is the
    /// sole source for the sync itself — health checks and encryption
    /// enforcement validate this same string. Falls back to the legacy
    /// credential chain only when unset (direct library use).
    /// </summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Allow a full sync that read 0 items to soft-delete a non-empty target.</summary>
    public bool AllowEmptyFullSync { get; set; }

    /// <summary>Authenticate to SQL with Entra ID instead of a connection-string password.</summary>
    public bool UseAzureIdentityForSql { get; set; }

    /// <summary>Enforce Encrypt=true / TrustServerCertificate=false on created connections.</summary>
    public bool EnforceSqlEncryption { get; set; } = true;

    /// <summary>Timeout for transactional apply commands (0 = fall back to CommandTimeoutSeconds).</summary>
    public int ApplyCommandTimeoutSeconds { get; set; }

    /// <summary>Days to keep soft-deleted rows before hard deletion. 0 disables retention.</summary>
    public int SoftDeleteRetentionDays { get; set; }

    /// <summary>Retries for the SQL apply phase (transient errors only, e.g. deadlocks).</summary>
    public int MaxRetries { get; set; } = 3;

    public int InitialRetryDelayMs { get; set; } = 1000;

    public CancellationToken CancellationToken { get; set; }

    /// <summary>Items read from SharePoint during the last transfer (streamed, not materialised).</summary>
    public int ItemsRead { get; private set; }

    /// <summary>Items successfully written during the last transfer.</summary>
    public int ProcessedItems { get; private set; }

    /// <summary>Items that failed to be written during the last transfer.</summary>
    public int FailedItems { get; private set; }

    /// <summary>SharePoint fields present on the list but absent from an explicit column mapping (not synced).</summary>
    public int SkippedFields { get; private set; }

    /// <summary>Fields excluded by mapping ignore flags or the global ignore list.</summary>
    public int IgnoredFields { get; private set; }

    /// <summary>Computed fields present on the list (never synced; SharePoint does not allow reading them back this way).</summary>
    private int ComputedFieldsSkipped { get; set; }

    public Dictionary<string, ColumnMapping>? ColumnMappings { get; private set; }

    /// <summary>Whether a configured datatype is a supported sized/bare SQL type.</summary>
    internal static bool IsSupportedConfiguredSqlType(string? dataType) =>
        SanitizeSqlType(dataType) != null;

    private static string? SanitizeSqlType(string? dataType)
    {
        if (dataType == null)
        {
            return null;
        }

        string trimmed = dataType.Trim();

        // Sized forms accepted for parameterized types: [nvarchar](100),
        // [nvarchar](MAX), [decimal](18,2) — validated strictly, canonicalized
        // without spaces. Anything else sized (or out of range) falls back.
        if (TryCanonicalizeSizedType(trimmed, out string? sized))
        {
            return sized;
        }

        if (!ValidSqlTypes.Contains(trimmed))
        {
            Logger.LogWarning(
                $"Configured SQL type '{trimmed}' is not recognized; using the inferred type instead.");
            return null;
        }

        if (TypesRequiringParameters.Contains(trimmed))
        {
            Logger.LogWarning(
                $"Configured SQL type '{trimmed}' has no length/precision; using the inferred type instead.");
            return null;
        }

        return trimmed;
    }

    /// <summary>Canonicalizes "[type](args)" forms if the type requires parameters and args are in range.</summary>
    private static bool TryCanonicalizeSizedType(string trimmed, out string? canonical)
    {
        canonical = null;

        int closeBracket = trimmed.IndexOf(']');
        if (trimmed.Length == 0 || trimmed[0] != '[' ||
            closeBracket < 0 ||
            closeBracket + 1 >= trimmed.Length ||
            trimmed[closeBracket + 1] != '(' ||
            !trimmed.EndsWith(')'))
        {
            return false;
        }

        string baseType = trimmed[..(closeBracket + 1)];
        if (!TypesRequiringParameters.Contains(baseType))
        {
            return false;
        }

        string args = trimmed[(closeBracket + 2)..^1].Trim();
        string baseName = SqlSyncStore.NormalizeBaseSqlType(baseType);

        if (string.Equals(args, "MAX", StringComparison.OrdinalIgnoreCase))
        {
            if (baseName is "nvarchar" or "varchar" or "varbinary")
            {
                canonical = $"{baseType}(MAX)";
                return true;
            }

            return false;
        }

        string[] parts = args.Split(',');
        if (baseName is "decimal")
        {
            if (parts.Length is < 1 or > 2 ||
                !int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int precision) ||
                precision is < 1 or > 38)
            {
                return false;
            }

            int scale = 0;
            if (parts.Length == 2 &&
                (!int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out scale) ||
                 scale < 0 || scale > precision))
            {
                return false;
            }

            canonical = $"{baseType}({precision},{scale})";
            return true;
        }

        // Character/binary lengths (nchar is capped at 4000 chars in SQL Server).
        int maxLength = baseName is "nvarchar" or "nchar" ? 4000 : 8000;
        if (parts.Length == 1 &&
            int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int length) &&
            length is >= 1 and <= 8000 &&
            length <= maxLength)
        {
            canonical = $"{baseType}({length})";
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        // Synchronous dispose cannot release the session applock; if it is
        // still held, destroy the pooled session instead of returning the
        // locked session to the pool. (Production code uses DisposeAsync,
        // which releases cleanly.)
        if (_store is { SyncLockHeld: true })
        {
            _store.ClearConnectionPool();
        }

        Connection?.Dispose();
        Connection = null;
        _store = null;
    }

    public async ValueTask DisposeAsync()
    {
        // Release the session sync lock explicitly *before* disposing the
        // connection: with pooling, Dispose returns the physical session to
        // the pool rather than ending it, so the lock would outlive the sync.
        if (_store != null)
        {
            try
            {
                await _store.ReleaseSyncLockAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogError("[Dispose] Failed to release sync lock; clearing pool so the locked session is destroyed", ex);
                _store.ClearConnectionPool();
            }
        }

        Dispose();
    }

    public async Task BuildAsync()
    {
        ArgumentNullException.ThrowIfNull(List);

        // A retry re-enters BuildAsync; never leak the previous connection (and the
        // synchronization lock it holds) when that happens.
        if (_store != null)
        {
            try
            {
                await _store.ReleaseSyncLockAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogError("[Build] Failed to release sync lock before rebuild; clearing pool so the locked session is destroyed", ex);
                _store.ClearConnectionPool();
            }
        }

        Connection?.Dispose();
        Connection = null;
        _store = null;

        Logger.Log(1, "[Build] Starting SQL build process for list: " + List.Name);

        string connectionString = !string.IsNullOrWhiteSpace(ConnectionString)
            ? ConnectionString
            : ConfigurationReader.GetSqlConnectionString();
        Logger.Log(1, "[Build] Establishing SQL connection...");
        var connection = await SqlConnectionFactory.CreateOpenConnectionAsync(
            connectionString, UseAzureIdentityForSql, CancellationToken, EnforceSqlEncryption).ConfigureAwait(false);
        Connection = connection;

        var store = new SqlSyncStore(
            connection, ToPascalCase(List.Name, false), CommandTimeoutSeconds, ApplyCommandTimeoutSeconds);
        _store = store;

        await store.AcquireSyncLockAsync(CancellationToken).ConfigureAwait(false);
        await store.EnsureMetadataTableAsync(CancellationToken).ConfigureAwait(false);

        CurrentTime = DateTime.UtcNow;

        (bool tableExists, DateTime? lastSync) =
            await store.GetTableExistsAndLastSyncAsync(CancellationToken).ConfigureAwait(false);

        if (lastSync.HasValue)
        {
            SyncMetrics.SetCheckpointAge(List.Name, DateTime.UtcNow - lastSync.Value);
        }

        // Restrict the SharePoint read to the mapped fields when the config
        // has an explicit column mapping. SPOList intersects these with the
        // list's real fields before paging, so stale names are harmless.
        var selectedColumns = ConfigurationReader.GetSelectedColumns(List.Name);
        if (selectedColumns != null)
        {
            List.RequestedFieldInternalNames = selectedColumns.Values
                .Where(mapping => !mapping.Ignore)
                .Select(mapping => mapping.Source)
                .ToArray();
        }

        if (DailyMode && tableExists && lastSync.HasValue)
        {
            Logger.Log(1, "[Build] Applying incremental filter: Modified >= " + lastSync.Value.ToString("O", CultureInfo.InvariantCulture));
            // Safety overlap: SharePoint Modified timestamps are server-clock,
            // the checkpoint is local-clock. If the host clock runs ahead,
            // an item edited during the previous run could carry a Modified
            // earlier than the persisted checkpoint and be missed forever by
            // a bare >= watermark. Re-reading the overlap window is safe
            // (idempotent upsert by SourceItemId).
            List.IncrementalFromUtc = ComputeIncrementalFrom(lastSync.Value);
            List.IncrementalToUtc = CurrentTime;
        }

        _readIsComplete = !List.IncrementalFromUtc.HasValue;

        Logger.Log(1, "[Build] Initializing SharePoint list structure...");
        using (Activity? readActivity = SyncTracing.Source.StartActivity("spo2sql.sharepoint.read", ActivityKind.Client))
        {
            readActivity?.SetTag(SyncTracing.ListTag, List.Name);
            // Metadata only (context + fields + prepared query); the items
            // themselves stream page-by-page during ApplyAsync.
            await List.LoadListMetadataAsync(CancellationToken).ConfigureAwait(false);
        }

        FNDictionary = new Dictionary<string, Field>(StringComparer.OrdinalIgnoreCase);
        BuildDictionary(selectedColumns);

        if (!tableExists)
        {
            Logger.Log(1, "[Build] Creating new table: " + TableName);
            await store.CreateTableAsync(_columns, CancellationToken).ConfigureAwait(false);
        }
        else
        {
            Logger.Log(1, "[Build] Updating existing table: " + TableName);
            // Drift check runs before any ALTER so a type mismatch aborts the
            // list cleanly instead of failing mid-bulk-copy (or truncating).
            IReadOnlyDictionary<string, string> existingTypes =
                await store.ValidateColumnTypesAsync(_columns, CancellationToken).ConfigureAwait(false);
            await store.AddMissingColumnsAsync(_columns, CancellationToken, existingTypes).ConfigureAwait(false);
        }
    }

    public Task DailyUpdateAsync() => ApplyAsync(fullSync: false);

    public Task CurrentTimeUpdateAsync() => ApplyAsync(fullSync: true);

    private async Task ApplyAsync(bool fullSync)
    {
        SqlSyncStore store = _store
            ?? throw new InvalidOperationException("BuildAsync must be called before applying data.");

        DateTime startedUtc = DateTime.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        Guid runId = Guid.NewGuid();
        string mode = (fullSync || _readIsComplete) ? "Full" : "Incremental";
        int itemsRead = 0;

        try
        {
            Logger.LogInformation($"[Apply] RunId={runId} list={List.Name} mode={mode}");

            var request = new ApplyRequest
            {
                Snapshot = CurrentTime,
                Checkpoint = CurrentTime,
                RunId = runId,
                Columns = _columns,
                Fields = _batchFields,
                // Items arrive via the paged apply below; each SharePoint page
                // is bulk-copied into staging as it is read.
                Items = [],
                BatchSize = BatchSize,
                AllowEmptyFullSync = AllowEmptyFullSync,
                FullSync = fullSync || _readIsComplete
            };

            using Activity? applyActivity = SyncTracing.Source.StartActivity("spo2sql.sql.apply", ActivityKind.Client);
            applyActivity?.SetTag(SyncTracing.ListTag, List.Name);
            applyActivity?.SetTag(SyncTracing.ModeTag, fullSync ? "full" : "incremental");

            async IAsyncEnumerable<IReadOnlyList<ISyncItem>> StreamItems()
            {
                await foreach (List<ListItem> page in List.ReadPagesAsync(CancellationToken).ConfigureAwait(false))
                {
                    var pageItems = new ISyncItem[page.Count];
                    for (int i = 0; i < page.Count; i++)
                    {
                        pageItems[i] = new ListItemSyncItem(page[i]);
                    }

                    itemsRead += pageItems.Length;
                    yield return pageItems;
                }
            }

            // The apply is a single idempotent transaction (staging upsert by
            // SourceItemId), so retrying it wholesale on transient SQL errors
            // (deadlock, timeout, Azure transient faults) is safe. Each attempt
            // gets a fresh page stream: ReadPagesAsync restarts at page one,
            // matching the rolled-back staging of the failed attempt.
            var retryPolicy = new RetryPolicy(MaxRetries, InitialRetryDelayMs);
            ApplyResult result = await retryPolicy.ExecuteWithRetryAsync(
                async () =>
                {
                    itemsRead = 0;
                    await store.EnsureConnectionForRetryAsync(CancellationToken).ConfigureAwait(false);
                    return await store.ApplyPagedAsync(request, StreamItems(), CancellationToken)
                        .ConfigureAwait(false);
                },
                CancellationToken,
                $"Apply SQL batch for '{List.Name}'").ConfigureAwait(false);

            ItemsRead = itemsRead;
            applyActivity?.SetTag(SyncTracing.RowsTag, itemsRead);
            ProcessedItems = result.Updated + result.Inserted;
            FailedItems = 0;

            Logger.Log(1, $"[Apply] Processed: {ProcessedItems}, Soft-deleted: {result.SoftDeleted}");

            stopwatch.Stop();

            if (SoftDeleteRetentionDays > 0)
            {
                try
                {
                    await store.DeleteExpiredSoftDeletedAsync(
                        SoftDeleteRetentionDays, DateTime.UtcNow, CancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException retentionCancelled)
                {
                    // The apply transaction already committed, so cancelling
                    // during housekeeping must not flip this list to Failed.
                    Logger.LogWarning(
                        "[Apply] Soft-delete retention cleanup was cancelled (sync data already committed): " +
                        retentionCancelled.Message);
                }
                catch (Exception retentionEx)
                {
                    // Retention is housekeeping: the sync itself already
                    // committed, so a cleanup failure must not fail the list.
                    Logger.LogError("[Apply] Soft-delete retention cleanup failed (sync data unaffected)", retentionEx);
                }
            }

            await TryRecordSyncRunAsync(store, new SyncRunRecord(
                runId, TableName, List.Name, mode, "Completed",
                itemsRead, result.Updated, result.Inserted, result.SoftDeleted,
                startedUtc, DateTime.UtcNow, stopwatch.ElapsedMilliseconds, null,
                SkippedFields, IgnoredFields))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            ItemsRead = itemsRead;
            Logger.LogError("[Apply] Critical failure during apply", ex);

            // Lock-held on retry re-acquire is another run's work-in-progress,
            // not this run's failure: no Failed history row (the outer layer
            // suppresses metrics/history for lock-held lists the same way).
            if (ex is SyncLockHeldException)
            {
                throw;
            }

            await TryRecordSyncRunAsync(store, new SyncRunRecord(
                runId, TableName, List.Name, mode, "Failed",
                itemsRead, 0, 0, 0,
                startedUtc, DateTime.UtcNow, stopwatch.ElapsedMilliseconds, ex.Message,
                SkippedFields, IgnoredFields))
                .ConfigureAwait(false);

            throw;
        }
    }

    private async Task TryRecordSyncRunAsync(SqlSyncStore store, SyncRunRecord record)
    {
        try
        {
            await store.RecordSyncRunAsync(record, CancellationToken.None).ConfigureAwait(false);
            return;
        }
        catch (Exception ex)
        {
            // History recording must never mask the sync outcome. When the
            // failure was the connection itself, retry once on a fresh
            // connection — durable history matters most exactly then.
            Logger.LogError("[Apply] Failed to record sync run history; retrying on a fresh connection", ex);
        }

        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            return;
        }

        try
        {
            await using var connection = await SqlConnectionFactory.CreateOpenConnectionAsync(
                ConnectionString, UseAzureIdentityForSql, CancellationToken.None, EnforceSqlEncryption).ConfigureAwait(false);
            var freshStore = new SqlSyncStore(connection, record.TableName, CommandTimeoutSeconds, ApplyCommandTimeoutSeconds);
            await freshStore.EnsureMetadataTableAsync(CancellationToken.None).ConfigureAwait(false);
            await freshStore.RecordSyncRunAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogError("[Apply] Failed to record sync run history on a fresh connection", ex);
        }
    }

    private void BuildDictionary(Dictionary<string, ColumnMapping>? selectedColumns = null)
    {
        Logger.Log(1, "[BuildDictionary] Building field name dictionary...");
        int processedFields = 0;
        int skippedFields = 0;
        int ignoredFields = 0;
        int computedFields = 0;

        // BuildAsync re-enters on retry; counters must not accumulate.
        SkippedFields = 0;
        IgnoredFields = 0;
        ComputedFieldsSkipped = 0;

        ColumnMappings = selectedColumns ?? ConfigurationReader.GetSelectedColumns(List.Name);
        HashSet<string>? ignoredColumns = ConfigurationReader.GetIgnoredColumns();

        foreach (Field field in List.Fields)
        {
            if (field.TypeAsString == "Computed")
            {
                computedFields++;
                continue;
            }

            // Fail fast on unexpected per-field errors: catching and
            // continuing here would silently drop the column from the
            // destination schema while the run still records Completed.
            string columnName = field.InternalName;

            // GlobalIgnore is a veto: it wins over every mapping mode
            // (per-list, global SelectColumns, or unmapped), matching the
            // documented "never synced, for any list" contract.
            if (ignoredColumns != null && ignoredColumns.Contains(columnName))
            {
                ignoredFields++;
                continue;
            }

            if (ColumnMappings != null)
            {
                if (ColumnMappings.TryGetValue(columnName, out var mapping))
                {
                    if (mapping.Ignore)
                    {
                        ignoredFields++;
                        continue;
                    }

                    string destinationName = mapping.Destination;
                    FNDictionary.Add(GetKeyName(destinationName, 1), field);
                    processedFields++;
                }
                else
                {
                    skippedFields++;
                }
            }
            else
            {
                FNDictionary.Add(GetKeyName(columnName, 1), field);
                processedFields++;
            }
        }

        SkippedFields = skippedFields;
        IgnoredFields = ignoredFields;
        ComputedFieldsSkipped = computedFields;

        BuildColumns();

        Logger.Log(1, $"[BuildDictionary] Dictionary built. Processed: {processedFields}, Skipped: {skippedFields}, Ignored: {ignoredFields}, Computed skipped: {computedFields}");
    }

    /// <summary>
    /// Resolves the supported destination columns once and snapshots them into a
    /// contiguous array reused by every row of the bulk-copy batch.
    /// </summary>
    private void BuildColumns()
    {
        var columns = new List<SqlColumn>(FNDictionary.Count);
        var fields = new List<(string Column, string Field)>(FNDictionary.Count);

        var unresolved = new List<string>();

        foreach (var mapping in FNDictionary)
        {
            if (TechnicalColumns.Contains(mapping.Key, StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Destination column '{mapping.Key}' collides with a column managed by the synchronizer.");
            }

            string? sqlType = ResolveSqlType(mapping.Value);
            if (sqlType == null)
            {
                // Never silently drop a mapped column: the run would report
                // Completed while data is missing. Collect all offenders so
                // one throw names every broken mapping.
                unresolved.Add(
                    $"column '{mapping.Key}' (field '{mapping.Value.InternalName}', SharePoint type '{mapping.Value.TypeAsString}')");
                continue;
            }

            columns.Add(new SqlColumn(mapping.Key, sqlType));
            fields.Add((mapping.Key, mapping.Value.InternalName));
        }

        if (unresolved.Count > 0)
        {
            throw new InvalidOperationException(
                "No SQL type could be resolved for mapped field(s): " +
                string.Join(", ", unresolved) +
                ". Set a datatype attribute in the XML configuration for these fields or fix the mapping.");
        }

        _columns = columns.ToArray();
        _batchFields = fields.ToArray();
    }

    private string? ResolveSqlType(Field field)
    {
        string? datatype = null;
        if (ColumnMappings != null &&
            ColumnMappings.TryGetValue(field.InternalName, out var mapping) &&
            !string.IsNullOrEmpty(mapping.DataType))
        {
            datatype = mapping.DataType;
        }

        return ResolveSqlType(field.TypeAsString, field.FromBaseType, datatype)
            ?? LogUnknownFieldType(field);
    }

    /// <summary>
    /// Pure type resolution (testable without CSOM objects): a valid
    /// configured datatype wins; an invalid/parameterless one falls back to
    /// the inferred type for the SharePoint field type; unknown field types
    /// resolve to null (the caller fails the list with full context).
    /// </summary>
    internal static string? ResolveSqlType(string? typeAsString, bool fromBaseType, string? datatype)
    {
        if (!string.IsNullOrEmpty(datatype) &&
            SanitizeSqlType(datatype) is string sanitized)
        {
            return sanitized;
        }

        return typeAsString switch
        {
            "Attachments" or "Boolean" => "[bit]",
            "Calculated" => "[sql_variant]",
            "Choice" or "MultiChoice" or "File" or "LookupMulti" or "Note" or "Text" or "URL" or
            "UserMulti" or "ContentTypeId" => "[nvarchar](MAX)",
            "Counter" or "Integer" or "ModStat" or "User" => "[int]",
            "Currency" or "Number" => "[float]",
            "DateTime" => "[datetime]",
            "Guid" => "[uniqueidentifier]",
            "Lookup" => fromBaseType ? "[nvarchar](MAX)" : "[int]",
            _ => null
        };
    }

    /// <summary>
    /// Safety overlap subtracted from the persisted checkpoint when seeding
    /// an incremental window. SharePoint Modified timestamps are server-clock;
    /// the checkpoint is local-clock — if the host clock runs ahead, an item
    /// edited during the previous run could carry a Modified earlier than the
    /// checkpoint and be missed forever by a bare >= watermark. Re-reading
    /// the overlap is safe (idempotent upsert by SourceItemId).
    /// </summary>
    internal static readonly TimeSpan IncrementalOverlap = TimeSpan.FromMinutes(5);

    internal static DateTime ComputeIncrementalFrom(DateTime lastSyncUtc) =>
        lastSyncUtc - IncrementalOverlap;

    internal static object ConvertFieldValue(object obj) => obj switch
    {
        FieldUserValue user => user.LookupId,
        FieldLookupValue lookup => lookup.LookupId,
        FieldUrlValue url => (object?)url.Url ?? DBNull.Value,
        ContentTypeId ctId => ctId.StringValue,
        DateTime dt => dt,
        string[] choices => choices.Length > 0 ? string.Join("; ", choices) : DBNull.Value,
        FieldUserValue[] users => users.Length > 0 ? JoinLookupIds(users.Select(user => user.LookupId)) : DBNull.Value,
        FieldLookupValue[] lookups => lookups.Length > 0 ? JoinLookupIds(lookups.Select(lookup => lookup.LookupId)) : DBNull.Value,
        null => DBNull.Value,
        _ => obj
    };

    private static string JoinLookupIds(IEnumerable<int> ids)
    {
        using IEnumerator<int> enumerator = ids.GetEnumerator();
        if (!enumerator.MoveNext())
        {
            return string.Empty;
        }

        int first = enumerator.Current;
        if (!enumerator.MoveNext())
        {
            return first.ToString(CultureInfo.InvariantCulture);
        }

        var sb = new StringBuilder();
        sb.Append(first.ToString(CultureInfo.InvariantCulture));
        do
        {
            sb.Append(';');
            sb.Append(enumerator.Current.ToString(CultureInfo.InvariantCulture));
        }
        while (enumerator.MoveNext());

        return sb.ToString();
    }

    private static string? LogUnknownFieldType(Field field)
    {
        Logger.Log(1, $"[SQLFieldType] Unknown field type encountered - Field: {field.Title}, Type: {field.TypeAsString}");
        return null;
    }

    private string GetKeyName(string key, int i = 1)
    {
        string testKey = i == 1 ? key : $"{key}{i}";
        return FNDictionary.ContainsKey(testKey) ? GetKeyName(key, i + 1) : testKey;
    }

    internal static string ToPascalCase(string text, bool internalName)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (internalName && text.StartsWith('_'))
        {
            text += "IN";
        }

        text = DecodeSharePointEscapes(text);

        var sanitized = new StringBuilder();
        foreach (char c in text)
        {
            sanitized.Append(char.IsLetterOrDigit(c) ? c : ' ');
        }

        return CultureInfo.InvariantCulture.TextInfo
            .ToTitleCase(sanitized.ToString())
            .Replace(" ", string.Empty);
    }

    /// <summary>
    /// Decodes SharePoint's _xHHHH_ internal-name escapes (e.g. _x0020_ →
    /// space, _x003a_ → ':') case-insensitively. Only the underscore-delimited
    /// form is an escape — literal "X0020" text in a name is preserved
    /// (the old blind substring replacements mangled legitimate names).
    /// </summary>
    private static string DecodeSharePointEscapes(string text)
    {
        var decoded = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '_' && i + 6 < text.Length &&
                (text[i + 1] is 'x' or 'X') && text[i + 6] == '_' &&
                int.TryParse(text.AsSpan(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code) &&
                code is >= 0 and <= 0xFFFF)
            {
                decoded.Append((char)code);
                i += 6;
                continue;
            }

            decoded.Append(text[i]);
        }

        return decoded.ToString();
    }
}
