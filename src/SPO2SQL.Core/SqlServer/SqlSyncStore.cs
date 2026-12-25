using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using SPO2SQL.Logging;

namespace SPO2SQL.SqlServer;

/// <summary>A destination column and its SQL type.</summary>
internal sealed record SqlColumn(string Name, string SqlType);

/// <summary>Everything needed to apply one batch of source items transactionally.</summary>
internal sealed record ApplyRequest
{
    /// <summary>Run-start UTC timestamp written to the Snapshot column.</summary>
    public required DateTime Snapshot { get; init; }

    /// <summary>Checkpoint persisted in the same transaction as the data.</summary>
    public required DateTime Checkpoint { get; init; }

    public required Guid RunId { get; init; }

    /// <summary>Mapped destination columns that have a supported SQL type.</summary>
    public required IReadOnlyList<SqlColumn> Columns { get; init; }

    /// <summary>Destination column to SharePoint internal field name pairs.</summary>
    public required (string Column, string Field)[] Fields { get; init; }

    public required IReadOnlyList<ISyncItem> Items { get; init; }

    public int BatchSize { get; init; } = 500;

    /// <summary>When true, rows no longer present at the source are soft-deleted.</summary>
    public bool FullSync { get; init; }

    /// <summary>
    /// When false (default), a full sync that staged 0 items refuses to
    /// soft-delete a non-empty target — guards against truncated reads.
    /// Set true only when the source list is genuinely empty.
    /// </summary>
    public bool AllowEmptyFullSync { get; init; }
}

internal sealed record ApplyResult(int Updated, int Inserted, int SoftDeleted);

/// <summary>
/// Thrown when another process is already synchronizing the same destination
/// table (session applock held). Distinct from a sync failure so the host can
/// exit 5 ("already running") instead of paging on a partial failure.
/// </summary>
internal sealed class SyncLockHeldException(string message) : InvalidOperationException(message);

/// <summary>One durable row of sync history, written after each list apply.</summary>
internal sealed record SyncRunRecord(
    Guid RunId,
    string TableName,
    string? ListName,
    string Mode,
    string Status,
    int ItemsRead,
    int ItemsUpdated,
    int ItemsInserted,
    int SoftDeleted,
    DateTime StartedUtc,
    DateTime? CompletedUtc,
    long DurationMs,
    string? Error,
    int SkippedFields = 0,
    int IgnoredFields = 0);

/// <summary>
/// Owns the SQL Server side of a list synchronization: schema evolution, checkpoint
/// metadata, a distributed lock and the transactional staging-based apply.
/// </summary>
internal sealed class SqlSyncStore
{
    private const string SchemaLockResource = "SPO2SQL:Schema";

    /// <summary>Current version of the metadata schema ([Metadata]/[SyncRuns]/[SchemaVersions]).</summary>
    internal const int CurrentSchemaVersion = 1;

    /// <summary>Above this many staged rows, indexing #staging pays for itself in the upsert joins.</summary>
    private const int StagingIndexThreshold = 1000;

    // Columns already verified present (plus the SourceItemId index) for a
    // table in this process, keyed by data source + database + table. A sync
    // run is a short-lived process and the per-table sync lock excludes a
    // concurrent run for the same table, so re-checking sys.columns and the
    // index metadata for every list is pure round-trip overhead.
    private static readonly ConcurrentDictionary<string, string[]> s_ensuredSchemas = new(StringComparer.OrdinalIgnoreCase);

    private readonly SqlConnection _connection;
    private readonly string _tableName;
    private readonly int _commandTimeoutSeconds;
    private readonly int _applyCommandTimeoutSeconds;

    // Session-scoped applock state. Explicitly released on dispose paths:
    // with connection pooling, Dispose() returns the physical session to the
    // pool instead of ending it, so the lock would otherwise outlive the sync.
    private bool _syncLockHeld;

    private SqlTransaction? _transaction;
    private bool _committed;

    public SqlSyncStore(
        SqlConnection connection,
        string tableName,
        int commandTimeoutSeconds,
        int applyCommandTimeoutSeconds = 0)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        _connection = connection;
        _tableName = tableName;
        _commandTimeoutSeconds = commandTimeoutSeconds;
        // A value <= 0 means "fall back to the general command timeout".
        _applyCommandTimeoutSeconds = applyCommandTimeoutSeconds > 0
            ? applyCommandTimeoutSeconds
            : commandTimeoutSeconds;
    }

    public string TableName => _tableName;

    /// <summary>Whether this store currently holds the session sync lock.</summary>
    internal bool SyncLockHeld => _syncLockHeld;

    /// <summary>
    /// Destroys the pooled physical session behind this store's connection.
    /// Used when releasing the session applock fails: without this, the
    /// still-locked session would return to the pool and block other runs.
    /// </summary>
    internal void ClearConnectionPool() => SqlConnection.ClearPool(_connection);

    private string SafeTable => $"[{Escape(_tableName)}]";

    /// <summary>
    /// Acquires a session-scoped exclusive lock for this table, preventing two
    /// processes from syncing the same list concurrently. Release it with
    /// <see cref="ReleaseSyncLockAsync"/> before disposing the connection:
    /// with pooling, Dispose alone returns the physical session (and its lock)
    /// to the pool instead of ending it.
    /// </summary>
    public async Task AcquireSyncLockAsync(CancellationToken cancellationToken)
    {
        // Optimistic: if the server grants the lock but the result is lost
        // (connection break), the held flag must already be set so retry/
        // dispose paths attempt release (or pool-clear) instead of leaking
        // the still-locked session back into the pool.
        _syncLockHeld = true;
        int result = await AcquireAppLockAsync(SyncLockResource(), lockTimeoutMs: 0, cancellationToken)
            .ConfigureAwait(false);

        if (result < 0)
        {
            _syncLockHeld = false;
            throw new SyncLockHeldException(
                $"Another synchronization is already running for table '{_tableName}' " +
                $"(sp_getapplock returned {result.ToString(CultureInfo.InvariantCulture)}).");
        }
    }

    public async Task ReleaseSyncLockAsync(CancellationToken cancellationToken)
    {
        if (!_syncLockHeld)
        {
            return;
        }

        try
        {
            await ReleaseAppLockAsync(SyncLockResource(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The sync lock belongs to this session; if release failed it
            // stays held while the session lives. The caller's pool-clear
            // alone does not destroy an open connection, so the locked
            // session could return to the pool and block later runs. Mark
            // the lock as no longer tracked by this store and recover the
            // session (same idiom as the schema-lock path) so the locked
            // session is destroyed instead of pooled.
            Logger.LogError("[SyncLock] Failed to release sync lock; recovering session", ex);
            _syncLockHeld = false;
            await RecoverSessionAfterLockReleaseFailureAsync().ConfigureAwait(false);
            throw;
        }

        _syncLockHeld = false;
    }

    /// <summary>
    /// Reopens a broken/closed connection, reacquires the sync lock on the new
    /// session, and re-ensures metadata. Called before each apply retry attempt
    /// so transient network faults that killed the physical session do not
    /// defeat the retry (and the retry never runs unlocked on a new session).
    /// </summary>
    public async Task EnsureConnectionForRetryAsync(CancellationToken cancellationToken)
    {
        if (_connection.State == ConnectionState.Open)
        {
            return;
        }

        try
        {
            _connection.Close();
        }
        catch (Exception ex)
        {
            Logger.LogError("[Retry] Closing broken connection failed", ex);
        }

        _syncLockHeld = false;
        await _connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await AcquireSyncLockAsync(cancellationToken).ConfigureAwait(false);
        await EnsureMetadataTableAsync(cancellationToken).ConfigureAwait(false);
    }

    private string SyncLockResource() => $"SPO2SQL:Sync:{_tableName}";

    public async Task EnsureMetadataTableAsync(CancellationToken cancellationToken)
    {
        // Fast path: the table already exists (the common case). Checking first
        // avoids serialising every parallel list on the schema lock below.
        await using (SqlCommand check = CreateCommand())
        {
            // The fast path must also require every object added by later
            // schema versions, or upgraded databases would never migrate.
            // Existence-only fast path (catalog queries, safe on missing
            // tables). Row-level version state is probed separately below,
            // because SQL Server binds table names at compile time even in
            // unreachable CASE branches.
            check.CommandText = @"
SELECT CASE
    WHEN OBJECT_ID(N'[Metadata]', N'U') IS NULL
      OR OBJECT_ID(N'[SyncRuns]', N'U') IS NULL
      OR OBJECT_ID(N'[SchemaVersions]', N'U') IS NULL
      OR COL_LENGTH(N'[Metadata]', N'LastRefreshDate') IS NULL
      OR COL_LENGTH(N'[SyncRuns]', N'RunId') IS NULL
      OR COL_LENGTH(N'[SyncRuns]', N'TableName') IS NULL
      OR COL_LENGTH(N'[SyncRuns]', N'StartedUtc') IS NULL
      OR COL_LENGTH(N'[SyncRuns]', N'SkippedFields') IS NULL
      OR COL_LENGTH(N'[SyncRuns]', N'IgnoredFields') IS NULL
      OR COL_LENGTH(N'[SchemaVersions]', N'Version') IS NULL
      OR COL_LENGTH(N'[SchemaVersions]', N'AppliedUtc') IS NULL
      OR COL_LENGTH(N'[SchemaVersions]', N'Description') IS NULL
      OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[SyncRuns]', N'U') AND name = N'IX_SyncRuns_StartedUtc')
      OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[SyncRuns]', N'U') AND name = N'IX_SyncRuns_TableName_StartedUtc')
    THEN 0 ELSE 1 END";
            object? exists = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (Convert.ToInt32(exists, CultureInfo.InvariantCulture) != 0)
            {
                // Objects exist; verify the version row state (missing row
                // heals below; newer-than-build falls through to the warning).
                await using SqlCommand versionProbe = CreateCommand();
                versionProbe.CommandText =
                    "SELECT COALESCE(MAX([Version]), 0) FROM [SchemaVersions]";
                int databaseVersion = Convert.ToInt32(
                    await versionProbe.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
                if (databaseVersion == CurrentSchemaVersion)
                {
                    return;
                }
            }
        }

        // Metadata is shared by every list, so serialise the one-time DDL across
        // concurrent list synchronizations instead of racing on CREATE TABLE.
        int result = await AcquireAppLockAsync(SchemaLockResource, lockTimeoutMs: 120_000, cancellationToken)
            .ConfigureAwait(false);
        if (result < 0)
        {
            throw new InvalidOperationException(
                $"Could not acquire the schema lock (sp_getapplock returned {result.ToString(CultureInfo.InvariantCulture)}).");
        }

        try
        {
            // Newer-schema ceiling: warn (don't mutate) when the database was
            // migrated by a newer build than this binary understands.
            await using (SqlCommand versionCheck = CreateCommand())
            {
                versionCheck.CommandText = "SELECT OBJECT_ID(N'[SchemaVersions]', N'U')";
                object? schemaVersionsId = await versionCheck.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                int databaseVersion = 0;
                if (schemaVersionsId is int)
                {
                    await using SqlCommand maxVersion = CreateCommand();
                    maxVersion.CommandText = "SELECT COALESCE(MAX([Version]), 0) FROM [SchemaVersions]";
                    databaseVersion = Convert.ToInt32(
                        await maxVersion.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                }
                if (databaseVersion > CurrentSchemaVersion)
                {
                    Logger.LogWarning(
                        $"[EnsureMetadata] Database schema version {databaseVersion} is newer than this build's {CurrentSchemaVersion}; " +
                        "continuing — objects from newer builds are left untouched.");
                }
            }

            await using SqlCommand command = CreateCommand();
            command.CommandText = $@"
IF OBJECT_ID(N'[Metadata]', N'U') IS NULL
BEGIN
    CREATE TABLE [Metadata]
    (
        [TableName] nvarchar(255) NOT NULL CONSTRAINT [PK_Metadata] PRIMARY KEY,
        [LastRefreshDate] datetime2 NULL
    );
END

IF COL_LENGTH(N'[Metadata]', N'LastRefreshDate') IS NULL
    ALTER TABLE [Metadata] ADD [LastRefreshDate] datetime2 NULL;

IF OBJECT_ID(N'[SyncRuns]', N'U') IS NULL
BEGIN
    CREATE TABLE [SyncRuns]
    (
        [RunId] uniqueidentifier NOT NULL CONSTRAINT [PK_SyncRuns] PRIMARY KEY,
        [TableName] nvarchar(255) NOT NULL,
        [ListName] nvarchar(255) NULL,
        [Mode] nvarchar(20) NOT NULL,
        [Status] nvarchar(20) NOT NULL,
        [ItemsRead] int NOT NULL,
        [ItemsUpdated] int NOT NULL,
        [ItemsInserted] int NOT NULL,
        [SoftDeleted] int NOT NULL,
        [StartedUtc] datetime2 NOT NULL,
        [CompletedUtc] datetime2 NULL,
        [DurationMs] bigint NOT NULL,
        [Error] nvarchar(4000) NULL,
        [SkippedFields] int NOT NULL CONSTRAINT [DF_SyncRuns_SkippedFields] DEFAULT (0),
        [IgnoredFields] int NOT NULL CONSTRAINT [DF_SyncRuns_IgnoredFields] DEFAULT (0)
    );
END

IF COL_LENGTH(N'[SyncRuns]', N'RunId') IS NULL
    ALTER TABLE [SyncRuns] ADD [RunId] uniqueidentifier NULL;

IF COL_LENGTH(N'[SyncRuns]', N'TableName') IS NULL
    ALTER TABLE [SyncRuns] ADD [TableName] nvarchar(255) NULL;

IF COL_LENGTH(N'[SyncRuns]', N'StartedUtc') IS NULL
    ALTER TABLE [SyncRuns] ADD [StartedUtc] datetime2 NULL;

IF OBJECT_ID(N'[SchemaVersions]', N'U') IS NULL
BEGIN
    CREATE TABLE [SchemaVersions]
    (
        [Version] int NOT NULL CONSTRAINT [PK_SchemaVersions] PRIMARY KEY,
        [AppliedUtc] datetime2 NOT NULL,
        [Description] nvarchar(400) NULL
    );
    INSERT INTO [SchemaVersions] ([Version], [AppliedUtc], [Description])
    VALUES ({CurrentSchemaVersion}, SYSUTCDATETIME(), N'Metadata + SyncRuns (incl. SkippedFields/IgnoredFields) + SyncRuns indexes');
END

IF COL_LENGTH(N'[SchemaVersions]', N'Version') IS NULL
    ALTER TABLE [SchemaVersions] ADD [Version] int NULL;

IF COL_LENGTH(N'[SchemaVersions]', N'AppliedUtc') IS NULL
    ALTER TABLE [SchemaVersions] ADD [AppliedUtc] datetime2 NULL;

IF COL_LENGTH(N'[SchemaVersions]', N'Description') IS NULL
    ALTER TABLE [SchemaVersions] ADD [Description] nvarchar(400) NULL;

-- Covers databases where [SchemaVersions] pre-exists without the row.
IF NOT EXISTS (SELECT 1 FROM [SchemaVersions] WHERE [Version] = {CurrentSchemaVersion})
    INSERT INTO [SchemaVersions] ([Version], [AppliedUtc], [Description])
    VALUES ({CurrentSchemaVersion}, SYSUTCDATETIME(), N'Metadata + SyncRuns (incl. SkippedFields/IgnoredFields) + SyncRuns indexes');

IF COL_LENGTH(N'[SyncRuns]', N'SkippedFields') IS NULL
    ALTER TABLE [SyncRuns] ADD [SkippedFields] int NOT NULL
        CONSTRAINT [DF_SyncRuns_SkippedFields] DEFAULT (0);

IF COL_LENGTH(N'[SyncRuns]', N'IgnoredFields') IS NULL
    ALTER TABLE [SyncRuns] ADD [IgnoredFields] int NOT NULL
        CONSTRAINT [DF_SyncRuns_IgnoredFields] DEFAULT (0);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[SyncRuns]', N'U') AND name = N'IX_SyncRuns_StartedUtc')
    CREATE INDEX [IX_SyncRuns_StartedUtc] ON [SyncRuns] ([StartedUtc]);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[SyncRuns]', N'U') AND name = N'IX_SyncRuns_TableName_StartedUtc')
    CREATE INDEX [IX_SyncRuns_TableName_StartedUtc] ON [SyncRuns] ([TableName], [StartedUtc]);";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await ReleaseAppLockAsync(SchemaLockResource, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The schema lock belongs to this session; if release failed
                // it stays held while the session lives. Destroy the session
                // (pool-clear + close) and reopen a fresh one, reacquiring
                // the sync lock this store already held, so no lock leaks.
                Logger.LogError("[EnsureMetadata] Failed to release schema lock; recovering session", ex);
                await RecoverSessionAfterLockReleaseFailureAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Table existence and checkpoint in a single round trip. Requires the
    /// [Metadata] table to exist — callers run EnsureMetadataTableAsync first.
    /// </summary>
    public async Task<(bool TableExists, DateTime? LastSync)> GetTableExistsAndLastSyncAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        command.CommandText = @"
SELECT CASE WHEN OBJECT_ID(@TableName, N'U') IS NULL THEN 0 ELSE 1 END,
       (SELECT LastRefreshDate FROM Metadata WHERE TableName = @BareTableName)";
        command.Parameters.Add("@TableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        command.Parameters.Add("@BareTableName", SqlDbType.NVarChar, 255).Value = _tableName;

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (false, null);
        }

        bool exists = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) != 0;
        object? lastSync = reader.IsDBNull(1) ? null : reader.GetValue(1);
        return (exists, ConvertLastSyncValue(lastSync));
    }

    private static DateTime? ConvertLastSyncValue(object? result)
    {
        if (result is null or DBNull)
        {
            return null;
        }

        if (result is DateTime value)
        {
            return DateTime.SpecifyKind(value, DateTimeKind.Utc);
        }

        return DateTime.TryParse(
            result.ToString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out DateTime parsed)
            ? parsed
            : null;
    }

    private string SchemaCacheKey() => $"{_connection.DataSource}|{_connection.Database}|{_tableName}";

    public async Task CreateTableAsync(IReadOnlyList<SqlColumn> columns, CancellationToken cancellationToken)
    {
        var definitions = new List<string>
        {
            $"[{SyncColumns.Snapshot}] datetime2 NULL",
            $"[{SyncColumns.SourceItemId}] int NULL",
            $"[{SyncColumns.IsDeleted}] bit NULL",
            $"[{SyncColumns.DeletedUtc}] datetime2 NULL",
            $"[{SyncColumns.SyncRunId}] uniqueidentifier NULL"
        };
        definitions.AddRange(columns.Select(column => $"[{Escape(column.Name)}] {column.SqlType} NULL"));

        await using SqlCommand command = CreateCommand();
        command.CommandText = $"CREATE TABLE {SafeTable} ({string.Join(", ", definitions)})";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await EnsureSourceItemIdIndexAsync(cancellationToken).ConfigureAwait(false);
        s_ensuredSchemas[SchemaCacheKey()] = new[]
        {
            SyncColumns.Snapshot,
            SyncColumns.SourceItemId,
            SyncColumns.IsDeleted,
            SyncColumns.DeletedUtc,
            SyncColumns.SyncRunId
        }.Concat(columns.Select(column => column.Name)).ToArray();
        Logger.Log(1, "[CreateTable] Successfully created table: " + _tableName);
    }

    /// <summary>
    /// Adds only missing columns. Existing columns, types and rows are never altered.
    /// The first time SourceItemId is added it is backfilled from a legacy ID column,
    /// when present, so old rows can participate in the upsert.
    /// </summary>
    public async Task AddMissingColumnsAsync(
        IReadOnlyList<SqlColumn> columns,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? existingColumnTypes = null)
    {
        var technical = new[]
        {
            new SqlColumn(SyncColumns.Snapshot, "datetime2"),
            new SqlColumn(SyncColumns.SourceItemId, "int"),
            new SqlColumn(SyncColumns.IsDeleted, "bit"),
            new SqlColumn(SyncColumns.DeletedUtc, "datetime2"),
            new SqlColumn(SyncColumns.SyncRunId, "uniqueidentifier")
        };

        string cacheKey = SchemaCacheKey();
        if (s_ensuredSchemas.TryGetValue(cacheKey, out string[]? ensuredColumns))
        {
            var ensured = new HashSet<string>(ensuredColumns, StringComparer.OrdinalIgnoreCase);
            if (technical.Concat(columns).All(column => ensured.Contains(column.Name)))
            {
                Logger.Log(1, $"[UpdateTableDesign] Schema already ensured for {_tableName}; skipping column check.");
                return;
            }
        }

        // Reuse the drift check's catalog snapshot when the caller already
        // fetched it (one sys.columns round trip instead of two).
        HashSet<string> existing = existingColumnTypes != null
            ? new HashSet<string>(existingColumnTypes.Keys, StringComparer.OrdinalIgnoreCase)
            : await GetExistingColumnsAsync(cancellationToken).ConfigureAwait(false);
        bool hadLegacyIdColumn = existing.Contains("ID");

        bool addedSourceItemId = false;
        int added = 0;

        foreach (SqlColumn column in technical.Concat(columns))
        {
            if (existing.Contains(column.Name))
            {
                continue;
            }

            await using SqlCommand command = CreateCommand();
            command.CommandText =
                $"ALTER TABLE {SafeTable} ADD [{Escape(column.Name)}] {column.SqlType} NULL";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            existing.Add(column.Name);
            added++;
            addedSourceItemId |= string.Equals(column.Name, SyncColumns.SourceItemId, StringComparison.OrdinalIgnoreCase);
        }

        // Idempotent: also runs when SourceItemId already existed but a prior
        // run was interrupted before backfilling legacy rows (they would
        // otherwise keep NULL ids and become permanent orphans).
        if (addedSourceItemId || hadLegacyIdColumn)
        {
            await BackfillSourceItemIdAsync(cancellationToken).ConfigureAwait(false);
        }

        await EnsureSourceItemIdIndexAsync(cancellationToken).ConfigureAwait(false);
        s_ensuredSchemas[cacheKey] = existing.ToArray();
        Logger.Log(1, $"[UpdateTableDesign] Design update completed. Added columns: {added}");
    }

    /// <summary>
    /// Applies a batch through a staging table inside one transaction: upsert by
    /// SourceItemId, optional soft delete, and the checkpoint update. Nothing is
    /// committed unless every step succeeds.
    /// </summary>
    public Task<ApplyResult> ApplyAsync(ApplyRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        return ApplyCoreAsync(
            request,
            async innerToken =>
            {
                await BulkCopyToStagingAsync(request, innerToken).ConfigureAwait(false);
                return request.Items.Count;
            },
            cancellationToken);
    }

    /// <summary>
    /// Streaming variant of <see cref="ApplyAsync"/>: each page is bulk-copied
    /// into staging as it arrives (bounding memory on large lists), then the
    /// same single-transaction upsert + checkpoint runs. A failure anywhere
    /// in the stream rolls the whole apply back, exactly like the batch path.
    /// <paramref name="request"/>.Items is ignored by this overload.
    /// </summary>
    public Task<ApplyResult> ApplyPagedAsync(
        ApplyRequest request,
        IAsyncEnumerable<IReadOnlyList<ISyncItem>> pages,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(pages);

        return ApplyCoreAsync(
            request,
            async innerToken =>
            {
                int total = 0;
                await foreach (IReadOnlyList<ISyncItem> page in pages
                                   .WithCancellation(innerToken)
                                   .ConfigureAwait(false))
                {
                    total += page.Count;
                    await BulkCopyPageToStagingAsync(request, page, innerToken).ConfigureAwait(false);
                }

                return total;
            },
            cancellationToken);
    }

    private async Task<ApplyResult> ApplyCoreAsync(
        ApplyRequest request,
        Func<CancellationToken, Task<int>> bulkCopyAllAsync,
        CancellationToken cancellationToken)
    {
        if (_transaction != null)
        {
            throw new InvalidOperationException("An apply operation is already in progress.");
        }

        _transaction = _connection.BeginTransaction($"{_tableName} TXN");
        _committed = false;

        try
        {
            await CreateStagingAsync(cancellationToken).ConfigureAwait(false);
            int totalItems = await bulkCopyAllAsync(cancellationToken).ConfigureAwait(false);
            // Index before dedupe: the dedupe EXISTS self-join then becomes
            // an index lookup per staged row instead of a staging scan.
            // (CreateStagingIndexAsync itself gates on the size threshold.)
            await CreateStagingIndexAsync(totalItems, cancellationToken).ConfigureAwait(false);
            await DedupeStagingAsync(cancellationToken).ConfigureAwait(false);

            if (request.FullSync && totalItems == 0 && !request.AllowEmptyFullSync)
            {
                int activeRows = await CountActiveRowsAsync(cancellationToken).ConfigureAwait(false);
                if (activeRows > 0)
                {
                    throw new InvalidOperationException(
                        $"Full sync for '{_tableName}' read 0 items but the target has {activeRows} active row(s); " +
                        "refusing to soft-delete everything. If the source list is genuinely empty, " +
                        "set Sql:AllowEmptyFullSync=true and re-run.");
                }
            }

            (int updated, int inserted) = await ApplyUpsertAsync(request, cancellationToken).ConfigureAwait(false);
            int softDeleted = request.FullSync
                ? await ApplySoftDeleteAsync(request, cancellationToken).ConfigureAwait(false)
                : 0;

            // Invariant check inside the transaction: a mismatch rolls back
            // data and checkpoint together instead of committing divergence.
            await AssertReconciledAsync(request, totalItems, updated, inserted, softDeleted, cancellationToken).ConfigureAwait(false);

            await SaveCheckpointAsync(request.Checkpoint, cancellationToken).ConfigureAwait(false);

            await _transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _committed = true;

            Logger.Log(1, $"[Apply] Committed. Updated: {updated}, Inserted: {inserted}, Soft-deleted: {softDeleted}");
            return new ApplyResult(updated, inserted, softDeleted);
        }
        catch
        {
            if (!_committed)
            {
                try
                {
                    await _transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception rollbackException)
                {
                    Logger.LogError("[Apply] Failed to roll back transaction", rollbackException);
                }
            }

            throw;
        }
        finally
        {
            try
            {
                _transaction?.Dispose();
            }
            catch (Exception disposeException)
            {
                Logger.LogError("[Apply] Failed to dispose transaction", disposeException);
            }

            _transaction = null;
        }
    }

    private async Task CreateStagingAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand(_transaction);
        // __seq gives bulk-copied rows a deterministic staging order for
        // de-duplication (last staged row per SourceItemId wins).
        command.CommandText = $"DROP TABLE IF EXISTS #staging; SELECT TOP (0) * INTO #staging FROM {SafeTable}; ALTER TABLE #staging ADD [__seq] bigint IDENTITY(1,1) NOT NULL;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task BulkCopyToStagingAsync(ApplyRequest request, CancellationToken cancellationToken) =>
        BulkCopyPageToStagingAsync(request, request.Items, cancellationToken);

    private async Task BulkCopyPageToStagingAsync(
        ApplyRequest request,
        IReadOnlyList<ISyncItem> items,
        CancellationToken cancellationToken)
    {
        using var bulkCopy = new SqlBulkCopy(_connection, SqlBulkCopyOptions.Default, _transaction)
        {
            DestinationTableName = "#staging",
            BatchSize = request.BatchSize,
            BulkCopyTimeout = _applyCommandTimeoutSeconds,
            EnableStreaming = true
        };

        bulkCopy.ColumnMappings.Add(SyncColumns.Snapshot, SyncColumns.Snapshot);
        bulkCopy.ColumnMappings.Add(SyncColumns.SourceItemId, SyncColumns.SourceItemId);
        foreach ((string column, string _) in request.Fields)
        {
            bulkCopy.ColumnMappings.Add(column, column);
        }

        using var reader = new ListItemDataReader(items, request.Fields, request.Snapshot, request.Columns);
        await bulkCopy.WriteToServerAsync(reader, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Collapses duplicate SourceItemIds in staging (possible when paging
    /// races concurrent source changes), keeping the last staged row. Without
    /// this, new IDs could collide on the target's filtered unique index and
    /// roll back the whole apply.
    /// </summary>
    private async Task DedupeStagingAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText = @"
DELETE s FROM #staging s
WHERE s.[SourceItemId] IS NOT NULL
  AND EXISTS (
      SELECT 1 FROM #staging o
      WHERE o.[SourceItemId] = s.[SourceItemId] AND o.[__seq] > s.[__seq])";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Verifies the staged set and the active target set agree after the
    /// upsert (and soft-delete, for full syncs). Uses DISTINCT id sets so
    /// legacy tables without the unique index (duplicate rows) cannot
    /// false-positive. Throws — rolling back the apply — on any divergence:
    /// staged ids missing from the active target, and (full sync only)
    /// active target ids that were not staged.
    /// </summary>
    private async Task AssertReconciledAsync(
        ApplyRequest request, int totalItems, int updated, int inserted, int softDeleted,
        CancellationToken cancellationToken)
    {
        // The staged side needs no DISTINCT: DedupeStagingAsync already ran.
        // Full-sync set equality is proven by subset + equal distinct counts
        // (finite sets), which is one index scan instead of a second
        // anti-join over the whole target after soft-delete just ran.
        // Incremental runs only check the subset term (their active set
        // legitimately contains untouched rows) — no target scan at all.
        string activeCountSql = request.FullSync
            ? $"(SELECT COUNT(DISTINCT [{SyncColumns.SourceItemId}]) FROM {SafeTable} " +
              $"WHERE ISNULL([{SyncColumns.IsDeleted}], 0) = 0 AND [{SyncColumns.SourceItemId}] IS NOT NULL)"
            : "0";
        string stagedCountSql = request.FullSync
            ? $"(SELECT COUNT(*) FROM #staging WHERE [{SyncColumns.SourceItemId}] IS NOT NULL)"
            : "0";

        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText = $@"
SELECT
  (SELECT COUNT(*) FROM (SELECT [{SyncColumns.SourceItemId}] AS Id FROM #staging
                          WHERE [{SyncColumns.SourceItemId}] IS NOT NULL) s
    WHERE NOT EXISTS (SELECT 1 FROM {SafeTable} t
                       WHERE t.[{SyncColumns.SourceItemId}] = s.Id
                         AND ISNULL(t.[{SyncColumns.IsDeleted}], 0) = 0)),
  {activeCountSql},
  {stagedCountSql};";

        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"Reconciliation check for '{_tableName}' returned no row; refusing to commit unverified.");
        }

        int stagedNotActive = reader.GetInt32(0);
        int activeDistinct = reader.GetInt32(1);
        int stagedDistinct = reader.GetInt32(2);

        // Subset (staged ⊆ active) held for both modes; for full syncs set
        // equality also needs equal distinct counts. Soft-delete already
        // guarantees active ⊆ staged, so unequal counts mean divergence.
        bool reconciled = stagedNotActive == 0 &&
            (!request.FullSync || activeDistinct == stagedDistinct);
        if (!reconciled)
        {
            throw new InvalidOperationException(
                $"Reconciliation failed for '{_tableName}': {stagedNotActive} staged SourceItemId(s) are not active " +
                $"in the target and distinct active/staged counts differ ({activeDistinct} active vs {stagedDistinct} staged) " +
                $"(fullSync={request.FullSync}, itemsRead={totalItems}, updated={updated}, inserted={inserted}, " +
                $"softDeleted={softDeleted}). Rolling back apply and checkpoint.");
        }

        Logger.LogInformation(
            $"[Reconcile] {_tableName}: staged and active SourceItemId sets agree (itemsRead={totalItems}).");
    }

    /// <summary>
    /// Fails when an existing destination column's type family differs from
    /// the resolved mapping, or when the existing column is narrower
    /// (shorter string length / lower precision) than the resolved type.
    /// Schema evolution is additive-only, so a drifted type can never be
    /// fixed automatically: surface it at build time instead of failing
    /// (or truncating) mid-bulk-copy. Wider existing columns are accepted.
    /// Returns the catalog snapshot (column name to type name) so callers
    /// can reuse it instead of re-querying sys.columns.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ValidateColumnTypesAsync(
        IReadOnlyList<SqlColumn> columns, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, ExistingColumnType> existing =
            await GetExistingColumnTypesAsync(cancellationToken).ConfigureAwait(false);

        var drift = new List<string>();
        foreach (SqlColumn column in columns)
        {
            if (!existing.TryGetValue(column.Name, out ExistingColumnType? existingType))
            {
                continue; // new column: AddMissingColumnsAsync will add it
            }

            string existingBase = NormalizeBaseSqlType(existingType.TypeName);
            string resolvedBase = NormalizeBaseSqlType(column.SqlType);

            if (!string.Equals(existingBase, resolvedBase, StringComparison.Ordinal))
            {
                drift.Add($"{column.Name}: existing [{existingType.TypeName}] != resolved {column.SqlType}");
            }
            else if (IsCharacterType(existingBase) &&
                     existingType.CharacterLength is int existingLength &&
                     ParseResolvedLength(column.SqlType) is int resolvedLength &&
                     existingLength < resolvedLength)
            {
                drift.Add(
                    $"{column.Name}: existing [{existingType.TypeName}] " +
                    $"({FormatLength(existingLength)}) is narrower than resolved {column.SqlType}");
            }
            else if (existingBase == "decimal" &&
                     ParseResolvedPrecisionScale(column.SqlType) is (int resolvedPrecision, int resolvedScale) &&
                     (existingType.Precision < resolvedPrecision ||
                      (existingType.Precision == resolvedPrecision && existingType.Scale < resolvedScale)))
            {
                drift.Add(
                    $"{column.Name}: existing [{existingType.TypeName}] ({existingType.Precision},{existingType.Scale}) " +
                    $"is narrower than resolved {column.SqlType}");
            }
        }

        if (drift.Count > 0)
        {
            throw new InvalidOperationException(
                $"Schema drift on table '{_tableName}': " + string.Join("; ", drift) +
                ". Existing columns are never altered automatically; migrate the column type manually " +
                "or drop and recreate the destination table, then re-run.");
        }

        return existing.ToDictionary(
            kv => kv.Key, kv => kv.Value.TypeName, StringComparer.OrdinalIgnoreCase);
    }

    private sealed record ExistingColumnType(string TypeName, int? CharacterLength, int Precision, int Scale);

    private static bool IsCharacterType(string baseType) =>
        baseType is "nvarchar" or "varchar" or "nchar" or "char";

    private static string FormatLength(int length) =>
        length == int.MaxValue ? "MAX" : length.ToString(CultureInfo.InvariantCulture);

    /// <summary>Extracts "(MAX)" / "(100)" from a resolved DDL fragment; null for bare types.</summary>
    internal static int? ParseResolvedLength(string sqlType)
    {
        string? parameters = ExtractTypeParameters(sqlType);
        if (parameters == null)
        {
            return null;
        }

        parameters = parameters.Trim();
        if (string.Equals(parameters, "MAX", StringComparison.OrdinalIgnoreCase))
        {
            return int.MaxValue;
        }

        return int.TryParse(parameters, NumberStyles.Integer, CultureInfo.InvariantCulture, out int length)
            ? length
            : null;
    }

    /// <summary>Extracts "(18,2)" precision/scale from a resolved DDL fragment; null when absent.</summary>
    internal static (int Precision, int Scale)? ParseResolvedPrecisionScale(string sqlType)
    {
        string? parameters = ExtractTypeParameters(sqlType);
        if (parameters == null)
        {
            return null;
        }

        string[] parts = parameters.Split(',');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int precision) ||
            !int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int scale))
        {
            return null;
        }

        return (precision, scale);
    }

    private static string? ExtractTypeParameters(string sqlType)
    {
        int open = sqlType.IndexOf('(');
        int close = sqlType.LastIndexOf(')');
        return open >= 0 && close > open ? sqlType[(open + 1)..close] : null;
    }

    /// <summary>Maps a DDL type fragment or catalog type name to its normalized base name.</summary>
    internal static string NormalizeBaseSqlType(string sqlType)
    {
        ArgumentNullException.ThrowIfNull(sqlType);

        string trimmed = sqlType.Trim().Replace("[", string.Empty, StringComparison.Ordinal)
            .Replace("]", string.Empty, StringComparison.Ordinal);
        int paren = trimmed.IndexOf('(');
        if (paren >= 0)
        {
            trimmed = trimmed[..paren];
        }

        trimmed = trimmed.Trim().ToLowerInvariant();
        return trimmed == "numeric" ? "decimal" : trimmed;
    }

    private async Task<IReadOnlyDictionary<string, ExistingColumnType>> GetExistingColumnTypesAsync(CancellationToken cancellationToken)
    {
        var types = new Dictionary<string, ExistingColumnType>(StringComparer.OrdinalIgnoreCase);

        await using SqlCommand command = CreateCommand();
        command.CommandText = @"
SELECT c.name, t.name, c.max_length, c.precision, c.scale
FROM sys.columns c
JOIN sys.types t ON t.user_type_id = c.user_type_id
WHERE c.object_id = OBJECT_ID(@TableName)";
        command.Parameters.Add("@TableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string typeName = reader.GetString(1);
            int maxLength = reader.GetInt16(2);
            int? characterLength = IsCharacterType(NormalizeBaseSqlType(typeName))
                ? (maxLength == -1
                    ? int.MaxValue
                    : NormalizeBaseSqlType(typeName) is "nvarchar" or "nchar" ? maxLength / 2 : maxLength)
                : null;
            types[reader.GetString(0)] = new ExistingColumnType(
                typeName, characterLength, reader.GetByte(3), reader.GetByte(4));
        }

        return types;
    }

    private async Task<int> CountActiveRowsAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText = $@"
SELECT COUNT(*) FROM {SafeTable}
WHERE ISNULL([{SyncColumns.IsDeleted}], 0) = 0 AND [{SyncColumns.SourceItemId}] IS NOT NULL";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    private async Task CreateStagingIndexAsync(int itemCount, CancellationToken cancellationToken)
    {
        if (itemCount < StagingIndexThreshold)
        {
            return;
        }

        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText =
            $"CREATE INDEX [IX_staging_{SyncColumns.SourceItemId}] ON #staging ([{SyncColumns.SourceItemId}]);";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<(int Updated, int Inserted)> ApplyUpsertAsync(ApplyRequest request, CancellationToken cancellationToken)
    {
        var setClauses = request.Columns
            .Select(column => $"t.[{Escape(column.Name)}] = s.[{Escape(column.Name)}]")
            .ToList();
        setClauses.Add($"t.[{SyncColumns.Snapshot}] = @snapshot");
        setClauses.Add($"t.[{SyncColumns.IsDeleted}] = 0");
        setClauses.Add($"t.[{SyncColumns.DeletedUtc}] = NULL");
        setClauses.Add($"t.[{SyncColumns.SyncRunId}] = @runId");

        var insertColumns = new List<string>
        {
            $"[{SyncColumns.SourceItemId}]",
            $"[{SyncColumns.Snapshot}]",
            $"[{SyncColumns.IsDeleted}]",
            $"[{SyncColumns.DeletedUtc}]",
            $"[{SyncColumns.SyncRunId}]"
        };
        insertColumns.AddRange(request.Columns.Select(column => $"[{Escape(column.Name)}]"));

        var selectValues = new List<string>
        {
            $"s.[{SyncColumns.SourceItemId}]",
            "@snapshot",
            "0",
            "NULL",
            "@runId"
        };
        selectValues.AddRange(request.Columns.Select(column => $"s.[{Escape(column.Name)}]"));

        // UPDATE and INSERT run as separate commands so each reports its own
        // affected-row count. (Previously a separate COUNT ... NOT EXISTS query
        // duplicated the INSERT's anti-join just to derive these numbers.)
        await using SqlCommand updateCommand = CreateCommand(_transaction);
        updateCommand.CommandText = $@"
UPDATE t SET {string.Join(", ", setClauses)}
FROM {SafeTable} AS t
INNER JOIN #staging AS s ON s.[{SyncColumns.SourceItemId}] = t.[{SyncColumns.SourceItemId}];";
        AddRunParameters(updateCommand, request);
        int updated = await updateCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await using SqlCommand insertCommand = CreateCommand(_transaction);
        insertCommand.CommandText = $@"
INSERT INTO {SafeTable} ({string.Join(", ", insertColumns)})
SELECT {string.Join(", ", selectValues)}
FROM #staging AS s
WHERE NOT EXISTS (
    SELECT 1 FROM {SafeTable} AS t
    WHERE t.[{SyncColumns.SourceItemId}] = s.[{SyncColumns.SourceItemId}]);";
        AddRunParameters(insertCommand, request);
        int inserted = await insertCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return (updated, inserted);
    }

    private async Task<int> ApplySoftDeleteAsync(ApplyRequest request, CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText = $@"
UPDATE t SET
    t.[{SyncColumns.IsDeleted}] = 1,
    t.[{SyncColumns.DeletedUtc}] = @snapshot,
    t.[{SyncColumns.Snapshot}] = @snapshot,
    t.[{SyncColumns.SyncRunId}] = @runId
FROM {SafeTable} AS t
WHERE ISNULL(t.[{SyncColumns.IsDeleted}], 0) = 0
  AND t.[{SyncColumns.SourceItemId}] IS NOT NULL
  AND NOT EXISTS (
      SELECT 1 FROM #staging AS s
      WHERE s.[{SyncColumns.SourceItemId}] = t.[{SyncColumns.SourceItemId}]);";
        AddRunParameters(command, request);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveCheckpointAsync(DateTime checkpoint, CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand(_transaction);
        command.CommandText = @"
UPDATE Metadata SET LastRefreshDate = @checkpoint WHERE TableName = @tableName;
IF @@ROWCOUNT = 0
    INSERT INTO Metadata (TableName, LastRefreshDate) VALUES (@tableName, @checkpoint);";
        command.Parameters.Add("@checkpoint", SqlDbType.DateTime2).Value = checkpoint;
        command.Parameters.Add("@tableName", SqlDbType.NVarChar, 255).Value = _tableName;

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Appends one sync-history row. Runs outside the apply transaction: the
    /// history is operational data and must never fail (or roll back) a sync
    /// that already committed — callers decide how to handle failures here.
    /// </summary>
    public async Task RecordSyncRunAsync(SyncRunRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using SqlCommand command = CreateCommand();
        command.CommandText = @"
INSERT INTO [SyncRuns]
    ([RunId], [TableName], [ListName], [Mode], [Status], [ItemsRead], [ItemsUpdated],
     [ItemsInserted], [SoftDeleted], [StartedUtc], [CompletedUtc], [DurationMs], [Error],
     [SkippedFields], [IgnoredFields])
VALUES
    (@runId, @tableName, @listName, @mode, @status, @itemsRead, @itemsUpdated,
     @itemsInserted, @softDeleted, @startedUtc, @completedUtc, @durationMs, @error,
     @skippedFields, @ignoredFields)";

        command.Parameters.Add("@runId", SqlDbType.UniqueIdentifier).Value = record.RunId;
        command.Parameters.Add("@tableName", SqlDbType.NVarChar, 255).Value = record.TableName;
        command.Parameters.Add("@listName", SqlDbType.NVarChar, 255).Value =
            string.IsNullOrWhiteSpace(record.ListName) ? DBNull.Value : record.ListName;
        command.Parameters.Add("@mode", SqlDbType.NVarChar, 20).Value = record.Mode;
        command.Parameters.Add("@status", SqlDbType.NVarChar, 20).Value = record.Status;
        command.Parameters.Add("@itemsRead", SqlDbType.Int).Value = record.ItemsRead;
        command.Parameters.Add("@itemsUpdated", SqlDbType.Int).Value = record.ItemsUpdated;
        command.Parameters.Add("@itemsInserted", SqlDbType.Int).Value = record.ItemsInserted;
        command.Parameters.Add("@softDeleted", SqlDbType.Int).Value = record.SoftDeleted;
        command.Parameters.Add("@startedUtc", SqlDbType.DateTime2).Value = record.StartedUtc;
        command.Parameters.Add("@completedUtc", SqlDbType.DateTime2).Value =
            record.CompletedUtc is DateTime completed ? completed : DBNull.Value;
        command.Parameters.Add("@durationMs", SqlDbType.BigInt).Value = record.DurationMs;
        command.Parameters.Add("@error", SqlDbType.NVarChar, 4000).Value =
            string.IsNullOrWhiteSpace(record.Error)
                ? DBNull.Value
                : TruncateError(record.Error);
        command.Parameters.Add("@skippedFields", SqlDbType.Int).Value = record.SkippedFields;
        command.Parameters.Add("@ignoredFields", SqlDbType.Int).Value = record.IgnoredFields;

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Hard-deletes soft-deleted rows older than the retention window.
    /// Returns 0 immediately when retention is disabled (days &lt;= 0).
    /// </summary>
    public async Task<int> DeleteExpiredSoftDeletedAsync(int retentionDays, DateTime utcNow, CancellationToken cancellationToken)
    {
        if (retentionDays <= 0)
        {
            return 0;
        }

        DateTime cutoff = utcNow.AddDays(-retentionDays);

        await EnsureRetentionIndexAsync(cancellationToken).ConfigureAwait(false);

        // Batched deletes: one unbounded DELETE would take escalating locks and
        // roll back entirely on timeout, re-doing all work next run. Legacy
        // rows soft-deleted before DeletedUtc existed fall back to Snapshot.
        // Two sargable statements (rather than one OR predicate) so the
        // filtered retention index serves both branches as seeks.
        const int retentionBatchSize = 2000;
        string deleteByDeletedUtcSql = $@"
DELETE TOP ({retentionBatchSize}) FROM {SafeTable}
WHERE [{SyncColumns.IsDeleted}] = 1
  AND [{SyncColumns.DeletedUtc}] IS NOT NULL AND [{SyncColumns.DeletedUtc}] < @cutoff";
        string deleteBySnapshotSql = $@"
DELETE TOP ({retentionBatchSize}) FROM {SafeTable}
WHERE [{SyncColumns.IsDeleted}] = 1
  AND [{SyncColumns.DeletedUtc}] IS NULL AND [{SyncColumns.Snapshot}] IS NOT NULL AND [{SyncColumns.Snapshot}] < @cutoff";
        int totalDeleted = 0;
        totalDeleted += await ExecuteBatchedDeleteAsync(
            _connection, _commandTimeoutSeconds, deleteByDeletedUtcSql, cutoff, retentionBatchSize, cancellationToken)
            .ConfigureAwait(false);
        totalDeleted += await ExecuteBatchedDeleteAsync(
            _connection, _commandTimeoutSeconds, deleteBySnapshotSql, cutoff, retentionBatchSize, cancellationToken)
            .ConfigureAwait(false);

        if (totalDeleted > 0)
        {
            Logger.LogInformation($"[Retention] Hard-deleted {totalDeleted} expired soft-deleted row(s) from {_tableName}.");
        }

        return totalDeleted;
    }

    /// <summary>
    /// Hard-deletes [SyncRuns] history older than <paramref name="cutoffUtc"/>
    /// in batches. Table-independent; the orchestrator calls this once per
    /// run instead of once per list. Returns the number of rows purged.
    /// </summary>
    public static async Task<int> PurgeSyncRunHistoryAsync(
        SqlConnection connection, int commandTimeoutSeconds, DateTime cutoffUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        const int purgeBatchSize = 500;
        return await ExecuteBatchedDeleteAsync(
            connection, commandTimeoutSeconds,
            $"DELETE TOP ({purgeBatchSize}) FROM [SyncRuns] WHERE [StartedUtc] < @cutoff",
            cutoffUtc, purgeBatchSize, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Repeatedly executes a batched DELETE ... WHERE column &lt; @cutoff until a short batch.</summary>
    private static async Task<int> ExecuteBatchedDeleteAsync(
        SqlConnection connection, int commandTimeoutSeconds, string commandText,
        DateTime cutoff, int batchSize, CancellationToken cancellationToken)
    {
        int totalDeleted = 0;
        while (true)
        {
            await using SqlCommand command = connection.CreateCommand();
            command.CommandTimeout = commandTimeoutSeconds;
            command.CommandText = commandText;
            command.Parameters.Add("@cutoff", SqlDbType.DateTime2).Value = cutoff;

            int deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            totalDeleted += deleted;
            if (deleted < batchSize)
            {
                return totalDeleted;
            }
        }
    }

    private static void AddRunParameters(SqlCommand command, ApplyRequest request)
    {
        command.Parameters.Add("@snapshot", SqlDbType.DateTime2).Value = request.Snapshot;
        command.Parameters.Add("@runId", SqlDbType.UniqueIdentifier).Value = request.RunId;
    }

    private async Task<HashSet<string>> GetExistingColumnsAsync(CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using SqlCommand command = CreateCommand();
        command.CommandText = "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@TableName)";
        command.Parameters.Add("@TableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    private async Task BackfillSourceItemIdAsync(CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        // Gate on the filtered-index seek first: any non-NULL SourceItemId
        // means backfill already happened (the backfill is one atomic UPDATE
        // that runs before any apply inserts, so a mixed NULL/non-NULL state
        // cannot arise through this app). Steady state then costs one index
        // seek instead of a full-table IS NULL scan on every run.
        command.CommandText = $@"
IF COL_LENGTH(@tableName, N'ID') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM {SafeTable}
                   WHERE [{SyncColumns.SourceItemId}] IS NOT NULL)
   AND EXISTS (SELECT 1 FROM {SafeTable}
               WHERE [{SyncColumns.SourceItemId}] IS NULL AND [ID] IS NOT NULL)
BEGIN
    UPDATE {SafeTable}
    SET [{SyncColumns.SourceItemId}] = TRY_CONVERT(int, [ID])
    WHERE [{SyncColumns.SourceItemId}] IS NULL AND [ID] IS NOT NULL;
END";
        command.Parameters.Add("@tableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ensures the filtered retention index used by the soft-delete purge.
    /// Created lazily on the first retention-enabled run for the table;
    /// the filtered subset (% soft-deleted) keeps its maintenance cost tiny.
    /// </summary>
    private async Task EnsureRetentionIndexAsync(CancellationToken cancellationToken)
    {
        string indexName = TruncateIndexName($"IX_{_tableName}_Retention");

        await using SqlCommand check = CreateCommand();
        check.CommandText = @"
SELECT 1 FROM sys.indexes
WHERE object_id = OBJECT_ID(@tableName) AND name = @indexName";
        check.Parameters.Add("@tableName", SqlDbType.NVarChar, 255).Value = SafeTable;
        check.Parameters.Add("@indexName", SqlDbType.NVarChar, 128).Value = indexName;
        if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) != null)
        {
            return;
        }

        await using SqlCommand create = CreateCommand();
        create.CommandText =
            $"CREATE INDEX [{Escape(indexName)}] ON {SafeTable} ([{SyncColumns.DeletedUtc}]) " +
            $"INCLUDE ([{SyncColumns.Snapshot}]) WHERE [{SyncColumns.IsDeleted}] = 1;";
        await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // The new index means s_ensuredSchemas no longer describes the table
        // fully; drop the cached entry so the next build re-verifies columns
        // (the drift/catalog snapshot path keeps this cheap).
        s_ensuredSchemas.TryRemove(SchemaCacheKey(), out _);
    }

    private async Task EnsureSourceItemIdIndexAsync(CancellationToken cancellationToken)
    {
        string indexName = TruncateIndexName($"IX_{_tableName}_{SyncColumns.SourceItemId}");

        // Inspect any existing index of this name: a pre-existing non-unique
        // index (older builds) is left untouched with a loud warning rather
        // than silently suppressing duplicate protection.
        await using (SqlCommand check = CreateCommand())
        {
            check.CommandText = @"
SELECT is_unique FROM sys.indexes
WHERE object_id = OBJECT_ID(@tableName) AND name = @indexName";
            check.Parameters.Add("@tableName", SqlDbType.NVarChar, 255).Value = SafeTable;
            check.Parameters.Add("@indexName", SqlDbType.NVarChar, 128).Value = indexName;
            object? existing = await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (existing != null)
            {
                if (Convert.ToInt32(existing, CultureInfo.InvariantCulture) == 0)
                {
                    Logger.LogWarning(
                        $"[EnsureIndex] Index '{indexName}' on {_tableName} exists but is non-unique; " +
                        "leaving it as-is. Run deployment/sql/unique-sourceitemid-index.sql to migrate.");
                }

                return;
            }
        }

        try
        {
            await using SqlCommand createUnique = CreateCommand();
            createUnique.CommandText =
                $"CREATE UNIQUE INDEX [{Escape(indexName)}] ON {SafeTable} ([{SyncColumns.SourceItemId}]) " +
                $"WHERE [{SyncColumns.SourceItemId}] IS NOT NULL;";
            await createUnique.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number is 1505 or 2601 or 2627)
        {
            // Legacy table with duplicate SourceItemIds: fall back to a
            // non-unique index so syncs can proceed, and point at the
            // migration script that deduplicates and upgrades it.
            Logger.LogError(
                $"[EnsureIndex] Cannot create unique index '{indexName}' on {_tableName} because duplicate " +
                $"SourceItemId values exist ({ex.Message}). Falling back to a non-unique index; run " +
                "deployment/sql/unique-sourceitemid-index.sql to deduplicate and migrate.", ex);

            await using SqlCommand createPlain = CreateCommand();
            createPlain.CommandText =
                $"CREATE INDEX [{Escape(indexName)}] ON {SafeTable} ([{SyncColumns.SourceItemId}]) " +
                $"WHERE [{SyncColumns.SourceItemId}] IS NOT NULL;";
            await createPlain.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Destroys the current pooled session (releasing any lock it holds) and
    /// reopens a fresh session, reacquiring the sync lock if this store held
    /// it. Best-effort: failures are logged, never thrown.
    /// </summary>
    private async Task RecoverSessionAfterLockReleaseFailureAsync()
    {
        try
        {
            ClearConnectionPool();
            if (_connection.State != ConnectionState.Open)
            {
                await _connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                _connection.Close();
                await _connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (_syncLockHeld)
            {
                _syncLockHeld = false;
                await AcquireSyncLockAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception recoverEx)
        {
            Logger.LogError("[EnsureMetadata] Session recovery after schema-lock failure failed", recoverEx);
        }
    }

    private async Task<int> AcquireAppLockAsync(string resource, int lockTimeoutMs, CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        if (lockTimeoutMs > 0)
        {
            // The command must outlive the lock wait, or it times out first.
            command.CommandTimeout = Math.Max(_commandTimeoutSeconds, (lockTimeoutMs / 1000) + 30);
        }
        command.CommandText = @"
DECLARE @result int;
EXEC @result = sp_getapplock
    @Resource = @resource,
    @LockMode = 'Exclusive',
    @LockOwner = 'Session',
    @LockTimeout = @lockTimeout;
SELECT @result;";
        command.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value = resource;
        command.Parameters.Add("@lockTimeout", SqlDbType.Int).Value = lockTimeoutMs;

        object? result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private async Task ReleaseAppLockAsync(string resource, CancellationToken cancellationToken)
    {
        await using SqlCommand command = CreateCommand();
        command.CommandText = "EXEC sp_releaseapplock @Resource = @resource, @LockOwner = 'Session';";
        command.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value = resource;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private SqlCommand CreateCommand(SqlTransaction? transaction = null)
    {
        SqlCommand command = _connection.CreateCommand();
        // Transactional apply commands (staging/index/upsert over potentially
        // huge batches) may need a longer budget than metadata lookups.
        command.CommandTimeout = transaction != null
            ? _applyCommandTimeoutSeconds
            : _commandTimeoutSeconds;
        command.Transaction = transaction;
        return command;
    }

    /// <summary>
    /// Bounds an index name to SQL Server's 128-char limit without collisions:
    /// overlong names keep a short prefix plus a hash suffix, so distinct
    /// long table names never truncate to the same index name.
    /// </summary>
    internal static string TruncateIndexName(string indexName)
    {
        ArgumentNullException.ThrowIfNull(indexName);

        if (indexName.Length <= 128)
        {
            return indexName;
        }

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(indexName)))[..8]
            .ToLowerInvariant();
        return $"{indexName[..119]}_{hash}";
    }

    private static string Escape(string identifier) => identifier.Replace("]", "]]", StringComparison.Ordinal);

    /// <summary>Truncates to the [SyncRuns].[Error] width without splitting a surrogate pair.</summary>
    private static string TruncateError(string error)
    {
        if (error.Length <= 4000)
        {
            return error;
        }

        string head = error[..4000];
        return char.IsHighSurrogate(head[^1]) ? head[..^1] : head;
    }
}
