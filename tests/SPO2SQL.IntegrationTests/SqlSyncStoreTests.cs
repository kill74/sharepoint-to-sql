using FluentAssertions;
using Microsoft.Data.SqlClient;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.IntegrationTests;

[Collection(SqlServerCollectionDefinition.Name)]
public sealed class SqlSyncStoreTests
{
    private static readonly DateTime T1 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T2 = new(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T3 = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static readonly SqlColumn[] Columns =
    [
        new("Title", "[nvarchar](100)"),
        new("Amount", "[decimal](18,2)")
    ];

    private static readonly (string Column, string Field)[] Fields =
    [
        ("Title", "Title"),
        ("Amount", "Amount")
    ];

    private readonly SqlServerFixture _fixture;

    public SqlSyncStoreTests(SqlServerFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class TestItem : ISyncItem
    {
        private readonly Dictionary<string, object?> _values;

        public TestItem(int id, Dictionary<string, object?> values)
        {
            Id = id;
            _values = values;
        }

        public int Id { get; }

        public object this[string fieldName] => _values.TryGetValue(fieldName, out object? value) ? value! : DBNull.Value;
    }

    private static TestItem Item(int id, string title, decimal amount) =>
        new(id, new Dictionary<string, object?>
        {
            ["Title"] = title,
            ["Amount"] = amount
        });

    private static ApplyRequest Request(DateTime snapshot, DateTime checkpoint, params ISyncItem[] items) => new()
    {
        Snapshot = snapshot,
        Checkpoint = checkpoint,
        RunId = Guid.NewGuid(),
        Columns = Columns,
        Fields = Fields,
        Items = items,
        BatchSize = 100
    };

    private static Task<ApplyResult> ApplyAsync(SqlSyncStore store, ApplyRequest request) =>
        store.ApplyAsync(request, CancellationToken.None);

    private static async Task<SqlSyncStore> CreateStoreAsync(SqlConnection connection, string table)
    {
        var store = new SqlSyncStore(connection, table, commandTimeoutSeconds: 60);
        await store.AcquireSyncLockAsync(CancellationToken.None);
        await store.EnsureMetadataTableAsync(CancellationToken.None);
        return store;
    }

    private static async Task<SqlSyncStore> CreateTableAsync(SqlConnection connection, string table)
    {
        SqlSyncStore store = await CreateStoreAsync(connection, table);
        await store.CreateTableAsync(Columns, CancellationToken.None);
        return store;
    }

    private static async Task<DateTime?> GetCheckpointAsync(SqlConnection connection, string table)
    {
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT LastRefreshDate FROM Metadata WHERE TableName = @table";
        command.Parameters.AddWithValue("@table", table);
        object? result = await command.ExecuteScalarAsync();
        return result is DateTime value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;
    }

    private sealed record Row(int SourceItemId, bool IsDeleted, string? Title, decimal? Amount, DateTime? DeletedUtc);

    private static async Task<List<Row>> GetRowsAsync(SqlConnection connection, string table)
    {
        var rows = new List<Row>();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = $@"
SELECT [{SyncColumns.SourceItemId}], [{SyncColumns.IsDeleted}], [Title], [Amount], [{SyncColumns.DeletedUtc}]
FROM [{table}]
ORDER BY [{SyncColumns.SourceItemId}], [{SyncColumns.Snapshot}]";
        await using SqlDataReader reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new Row(
                reader.GetInt32(0),
                !reader.IsDBNull(1) && reader.GetBoolean(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                reader.IsDBNull(4) ? null : reader.GetDateTime(4)));
        }

        return rows;
    }

    [Fact]
    public async Task CreateTable_AddsTechnicalColumnsAndSourceIndex()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Create";

        await CreateTableAsync(connection, table);

        var columns = new List<string>();
        await using (SqlCommand command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@table)";
            command.Parameters.AddWithValue("@table", $"[{table}]");
            await using SqlDataReader reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(0));
            }
        }

        columns.Should().Contain(["Snapshot", "SourceItemId", "IsDeleted", "DeletedUtc", "SyncRunId", "Title", "Amount"]);

        await using SqlCommand indexCommand = connection.CreateCommand();
        indexCommand.CommandText = @"
SELECT COUNT(*) FROM sys.indexes
WHERE object_id = OBJECT_ID(@table) AND name = @index";
        indexCommand.Parameters.AddWithValue("@table", $"[{table}]");
        indexCommand.Parameters.AddWithValue("@index", $"IX_{table}_SourceItemId");
        object? indexCount = await indexCommand.ExecuteScalarAsync();
        Convert.ToInt32(indexCount, System.Globalization.CultureInfo.InvariantCulture).Should().Be(1);

        await using SqlCommand uniqueCommand = connection.CreateCommand();
        uniqueCommand.CommandText = @"
SELECT is_unique FROM sys.indexes
WHERE object_id = OBJECT_ID(@table) AND name = @index";
        uniqueCommand.Parameters.AddWithValue("@table", $"[{table}]");
        uniqueCommand.Parameters.AddWithValue("@index", $"IX_{table}_SourceItemId");
        object? isUnique = await uniqueCommand.ExecuteScalarAsync();
        Convert.ToInt32(isUnique, System.Globalization.CultureInfo.InvariantCulture).Should().Be(1);
    }

    [Fact]
    public async Task Retention_AndSyncRunHistory_Work()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Retention";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        await ApplyAsync(store, Request(T1, T1, Item(1, "one", 10m), Item(2, "two", 20m)) with { FullSync = true });
        await ApplyAsync(store, Request(T2, T2, Item(2, "two", 20m)) with { FullSync = true });

        // Retention window not yet reached: soft-deleted row is kept.
        (await store.DeleteExpiredSoftDeletedAsync(30, T2, CancellationToken.None)).Should().Be(0);
        (await GetRowsAsync(connection, table)).Should().HaveCount(2);

        // Past the window: the soft-deleted row is hard-deleted.
        (await store.DeleteExpiredSoftDeletedAsync(30, T2.AddDays(31), CancellationToken.None)).Should().Be(1);
        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().ContainSingle();
        rows[0].SourceItemId.Should().Be(2);

        var runId = Guid.NewGuid();
        await store.RecordSyncRunAsync(new SyncRunRecord(
            runId, table, "RetentionList", "Full", "Completed",
            ItemsRead: 1, ItemsUpdated: 1, ItemsInserted: 0, SoftDeleted: 1,
            StartedUtc: T2, CompletedUtc: T2.AddSeconds(2), DurationMs: 2000, Error: null),
            CancellationToken.None);

        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = @"
SELECT [Status], [ItemsUpdated], [DurationMs] FROM [SyncRuns] WHERE [RunId] = @runId";
        command.Parameters.AddWithValue("@runId", runId);
        await using (SqlDataReader reader = await command.ExecuteReaderAsync())
        {
            reader.Read().Should().BeTrue();
            reader.GetString(0).Should().Be("Completed");
            reader.GetInt32(1).Should().Be(1);
            reader.GetInt64(2).Should().Be(2000);
        }

        // Soft-delete retention no longer purges history (the orchestrator
        // purges SyncRuns once per run); the dedicated purge removes rows
        // older than the cutoff.
        await store.DeleteExpiredSoftDeletedAsync(30, T2.AddDays(31), CancellationToken.None);
        await using SqlCommand purgeCheck = connection.CreateCommand();
        purgeCheck.CommandText = "SELECT COUNT(*) FROM [SyncRuns] WHERE [RunId] = @runId";
        purgeCheck.Parameters.AddWithValue("@runId", runId);
        Convert.ToInt32(await purgeCheck.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(1, "per-table retention does not purge history anymore");

        await SqlSyncStore.PurgeSyncRunHistoryAsync(
            connection, commandTimeoutSeconds: 60, cutoffUtc: T2.AddDays(1), CancellationToken.None);
        Convert.ToInt32(await purgeCheck.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(0, "the once-per-run history purge removes expired rows");

        // Retention lazily created its filtered index on this table.
        await using SqlCommand indexCheck = connection.CreateCommand();
        indexCheck.CommandText =
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(@table) AND name = N'IX_T_Retention_Retention'";
        indexCheck.Parameters.AddWithValue("@table", $"[{table}]");
        Convert.ToInt32(await indexCheck.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(1);
    }

    [Fact]
    public async Task FullSync_InsertsItemsAndAdvancesCheckpoint()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Full";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        await ApplyAsync(store, Request(T1, T1, Item(1, "one", 10m), Item(2, "two", 20m)) with { FullSync = true });

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().HaveCount(2);
        rows.Should().AllSatisfy(row => row.IsDeleted.Should().BeFalse());
        (await GetCheckpointAsync(connection, table)).Should().Be(T1);
    }

    [Fact]
    public async Task IncrementalRuns_KeepEarlierUpdates_AndNeverDuplicate()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Incremental";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        await ApplyAsync(store, Request(T1, T1, Item(1, "one", 10m), Item(2, "two", 20m)) with { FullSync = true });
        await ApplyAsync(store, Request(T2, T2, Item(1, "one-updated", 11m)));
        await ApplyAsync(store, Request(T3, T3, Item(2, "two-updated", 21m)));

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().HaveCount(2);
        rows[0].Title.Should().Be("one-updated");
        rows[1].Title.Should().Be("two-updated");
        (await GetCheckpointAsync(connection, table)).Should().Be(T3);
    }

    [Fact]
    public async Task FullSync_SoftDeletesItemsMissingFromSource()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Deletes";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        await ApplyAsync(store, Request(T1, T1, Item(1, "one", 10m), Item(2, "two", 20m)) with { FullSync = true });
        await ApplyAsync(store, Request(T2, T2, Item(2, "two", 20m)) with { FullSync = true });

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().HaveCount(2);
        rows.Single(row => row.SourceItemId == 1).IsDeleted.Should().BeTrue();
        rows.Single(row => row.SourceItemId == 1).DeletedUtc.Should().Be(T2);
        rows.Single(row => row.SourceItemId == 2).IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task IncrementalRun_DoesNotSoftDeleteMissingItems()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_NoDeletes";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        await ApplyAsync(store, Request(T1, T1, Item(1, "one", 10m), Item(2, "two", 20m)) with { FullSync = true });
        await ApplyAsync(store, Request(T2, T2, Item(2, "two-updated", 22m)));

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().HaveCount(2);
        rows.Should().AllSatisfy(row => row.IsDeleted.Should().BeFalse());
    }

    [Fact]
    public async Task ReapplyingSameBatch_IsIdempotent()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Idempotent";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        ApplyRequest request = Request(T1, T1, Item(1, "one", 10m), Item(2, "two", 20m)) with { FullSync = true };
        await ApplyAsync(store, request);
        await ApplyAsync(store, request);

        (await GetRowsAsync(connection, table)).Should().HaveCount(2);
    }

    [Fact]
    public async Task FailedApply_RollsBackRowsAndCheckpoint()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Rollback";

        var narrowColumns = new[]
        {
            new SqlColumn("Title", "[nvarchar](10)"),
            new SqlColumn("Amount", "[decimal](18,2)")
        };
        var store = new SqlSyncStore(connection, table, commandTimeoutSeconds: 60);
        await store.AcquireSyncLockAsync(CancellationToken.None);
        await store.EnsureMetadataTableAsync(CancellationToken.None);
        await store.CreateTableAsync(narrowColumns, CancellationToken.None);

        await ApplyAsync(store, Request(T1, T1, Item(1, "short", 1m)) with
        {
            Columns = narrowColumns,
            Fields = [("Title", "Title")],
            FullSync = true
        });

        var failingRequest = Request(T2, T2, Item(2, new string('x', 50), 2m)) with
        {
            Columns = narrowColumns,
            Fields = [("Title", "Title")]
        };

        Func<Task> act = () => ApplyAsync(store, failingRequest);
        var failure = await act.Should().ThrowAsync<InvalidOperationException>();
        failure.Which.Message.Should().Contain("cannot be converted");
        failure.Which.InnerException!.Message.Should().Contain("truncated");

        (await GetCheckpointAsync(connection, table)).Should().Be(T1);
        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().ContainSingle();
        rows[0].SourceItemId.Should().Be(1);
    }

    [Fact]
    public async Task SyncLock_BlocksAConcurrentStore_AndIsReleasedOnDispose()
    {
        _fixture.SkipIfUnavailable();

        const string table = "T_Lock";

        await using (var firstConnection = new SqlConnection(_fixture.ConnectionString))
        {
            await firstConnection.OpenAsync();
            SqlSyncStore first = await CreateStoreAsync(firstConnection, table);

            await using (var secondConnection = new SqlConnection(_fixture.ConnectionString))
            {
                await secondConnection.OpenAsync();
                var second = new SqlSyncStore(secondConnection, table, commandTimeoutSeconds: 60);
                Func<Task> act = () => second.AcquireSyncLockAsync(CancellationToken.None);
                await act.Should().ThrowAsync<SyncLockHeldException>();
            }
        }

        await using var thirdConnection = new SqlConnection(_fixture.ConnectionString);
        await thirdConnection.OpenAsync();
        var third = new SqlSyncStore(thirdConnection, table, commandTimeoutSeconds: 60);
        await third.AcquireSyncLockAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AddMissingColumns_IsAdditive_AndBackfillsSourceItemIdFromLegacyId()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Legacy";

        await using (SqlCommand create = connection.CreateCommand())
        {
            create.CommandText = $@"
CREATE TABLE [{table}] ([Snapshot] datetime2 NULL, [ID] int NULL, [Title] nvarchar(100) NULL);
INSERT INTO [{table}] ([Snapshot], [ID], [Title]) VALUES (@snapshot, 7, N'legacy');";
            create.Parameters.AddWithValue("@snapshot", T1);
            await create.ExecuteNonQueryAsync();
        }

        var store = new SqlSyncStore(connection, table, commandTimeoutSeconds: 60);
        await store.AcquireSyncLockAsync(CancellationToken.None);
        await store.EnsureMetadataTableAsync(CancellationToken.None);
        await store.AddMissingColumnsAsync(
            [new SqlColumn("Title", "[nvarchar](100)"), new SqlColumn("Amount", "[decimal](18,2)")],
            CancellationToken.None);

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().ContainSingle();
        rows[0].SourceItemId.Should().Be(7);
        rows[0].Title.Should().Be("legacy");
    }

    [Fact]
    public async Task TableStateAndSchemaCache_ReportCheckpoint_AndSkipRecheck()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_TableState";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        (bool existsBefore, DateTime? lastBefore) = await store.GetTableExistsAndLastSyncAsync(CancellationToken.None);
        existsBefore.Should().BeTrue();
        lastBefore.Should().BeNull();

        await ApplyAsync(store, Request(T1, T1, Item(1, "one", 10m)) with { FullSync = true });

        (bool existsAfter, DateTime? lastAfter) = await store.GetTableExistsAndLastSyncAsync(CancellationToken.None);
        existsAfter.Should().BeTrue();
        lastAfter.Should().Be(T1);

        // A fresh store for the same table hits the ensured-schema cache; the
        // call must remain a no-op that preserves existing rows.
        var secondStore = new SqlSyncStore(connection, table, commandTimeoutSeconds: 60);
        await secondStore.AddMissingColumnsAsync(Columns, CancellationToken.None);
        await secondStore.AddMissingColumnsAsync(Columns, CancellationToken.None);

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().ContainSingle();
        rows[0].Title.Should().Be("one");
    }

    private static async IAsyncEnumerable<IReadOnlyList<ISyncItem>> PageStream(params ISyncItem[][] pages)
    {
        foreach (ISyncItem[] page in pages)
        {
            await Task.Yield();
            yield return page;
        }
    }

    [Fact]
    public async Task PagedApply_StagesEveryPage_AndAdvancesCheckpoint()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Paged";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        ApplyRequest request = Request(T1, T1) with { FullSync = true };
        ApplyResult result = await store.ApplyPagedAsync(
            request,
            PageStream(
                [Item(1, "one", 10m), Item(2, "two", 20m)],
                [Item(3, "three", 30m)]),
            CancellationToken.None);

        result.Updated.Should().Be(0);
        result.Inserted.Should().Be(3);

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().HaveCount(3);
        rows[2].Title.Should().Be("three");
        (await GetCheckpointAsync(connection, table)).Should().Be(T1);
    }

    [Fact]
    public async Task PagedApply_WhenStreamFails_RollsBackRowsAndCheckpoint()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_PagedFail";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        static async IAsyncEnumerable<IReadOnlyList<ISyncItem>> FailingStream()
        {
            yield return new ISyncItem[] { Item(1, "one", 10m) };
            await Task.Yield();
            throw new InvalidOperationException("stream broke");
        }

        ApplyRequest request = Request(T1, T1) with { FullSync = true };
        Func<Task> act = () => store.ApplyPagedAsync(request, FailingStream(), CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>();

        (await GetRowsAsync(connection, table)).Should().BeEmpty();
        (await GetCheckpointAsync(connection, table)).Should().BeNull();
    }

    [Fact]
    public async Task SyncLock_ReleaseAllowsAnotherConnectionToSync()
    {
        _fixture.SkipIfUnavailable();

        const string table = "T_LockRelease";

        await using var firstConnection = new SqlConnection(_fixture.ConnectionString);
        await firstConnection.OpenAsync();
        var first = new SqlSyncStore(firstConnection, table, commandTimeoutSeconds: 60);
        await first.AcquireSyncLockAsync(CancellationToken.None);

        await using var secondConnection = new SqlConnection(_fixture.ConnectionString);
        await secondConnection.OpenAsync();
        var second = new SqlSyncStore(secondConnection, table, commandTimeoutSeconds: 60);

        Func<Task> blocked = () => second.AcquireSyncLockAsync(CancellationToken.None);
        await blocked.Should().ThrowAsync<SyncLockHeldException>();

        await first.ReleaseSyncLockAsync(CancellationToken.None);
        await second.AcquireSyncLockAsync(CancellationToken.None);
        await second.ReleaseSyncLockAsync(CancellationToken.None);
    }

    [Fact]
    public async Task PagedApply_DuplicateIds_LastStagedRowWins()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_PagedDupes";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        ApplyResult result = await store.ApplyPagedAsync(
            Request(T1, T1) with { FullSync = true },
            PageStream(
                [Item(1, "first", 10m)],
                [Item(1, "second", 11m), Item(2, "two", 20m)]),
            CancellationToken.None);

        result.Inserted.Should().Be(2);
        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().HaveCount(2);
        rows[0].Title.Should().Be("second");
        rows[0].Amount.Should().Be(11m);
    }

    [Fact]
    public async Task EmptyFullSync_RefusesToWipeTarget_UnlessAllowed()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_EmptyGuard";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        await ApplyAsync(store, Request(T1, T1, Item(1, "one", 10m), Item(2, "two", 20m)) with { FullSync = true });

        Func<Task> act = () => ApplyAsync(store, Request(T2, T2) with { FullSync = true });
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*read 0 items*");

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().HaveCount(2);
        rows.Should().AllSatisfy(row => row.IsDeleted.Should().BeFalse());
        (await GetCheckpointAsync(connection, table)).Should().Be(T1);

        await ApplyAsync(store, Request(T3, T3) with { FullSync = true, AllowEmptyFullSync = true });
        rows = await GetRowsAsync(connection, table);
        rows.Should().AllSatisfy(row => row.IsDeleted.Should().BeTrue());
    }

    [Fact]
    public async Task AddMissingColumns_BackfillsWhenSourceItemIdColumnAlreadyExists()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_BackfillExisting";

        await using (SqlCommand create = connection.CreateCommand())
        {
            create.CommandText = $@"
CREATE TABLE [{table}] ([Snapshot] datetime2 NULL, [SourceItemId] int NULL, [ID] int NULL, [Title] nvarchar(100) NULL);
INSERT INTO [{table}] ([Snapshot], [SourceItemId], [ID], [Title]) VALUES (@snapshot, NULL, 7, N'legacy');";
            create.Parameters.AddWithValue("@snapshot", T1);
            await create.ExecuteNonQueryAsync();
        }

        var store = new SqlSyncStore(connection, table, commandTimeoutSeconds: 60);
        await store.AcquireSyncLockAsync(CancellationToken.None);
        await store.EnsureMetadataTableAsync(CancellationToken.None);
        await store.AddMissingColumnsAsync(Columns, CancellationToken.None);

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().ContainSingle();
        rows[0].SourceItemId.Should().Be(7);
    }

    [Fact]
    public async Task AddMissingColumns_DuplicateIds_FallsBackToNonUniqueIndex()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_DupIndex";

        await using (SqlCommand create = connection.CreateCommand())
        {
            create.CommandText = $@"
CREATE TABLE [{table}] ([Snapshot] datetime2 NULL, [SourceItemId] int NULL, [IsDeleted] bit NULL, [DeletedUtc] datetime2 NULL, [SyncRunId] uniqueidentifier NULL, [Title] nvarchar(100) NULL, [Amount] decimal(18,2) NULL);
INSERT INTO [{table}] ([SourceItemId], [Title]) VALUES (1, N'a'), (1, N'b');";
            await create.ExecuteNonQueryAsync();
        }

        var store = new SqlSyncStore(connection, table, commandTimeoutSeconds: 60);
        await store.AcquireSyncLockAsync(CancellationToken.None);
        await store.EnsureMetadataTableAsync(CancellationToken.None);
        await store.AddMissingColumnsAsync(Columns, CancellationToken.None);

        await using SqlCommand indexCommand = connection.CreateCommand();
        indexCommand.CommandText = @"
SELECT is_unique FROM sys.indexes
WHERE object_id = OBJECT_ID(@table) AND name = @index";
        indexCommand.Parameters.AddWithValue("@table", $"[{table}]");
        indexCommand.Parameters.AddWithValue("@index", $"IX_{table}_SourceItemId");
        Convert.ToInt32(await indexCommand.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(0);
    }

    [Fact]
    public async Task LargeBatch_AppliesThroughStagingIndex_AndReportsCounts()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Large";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        // >1000 rows exercises the #staging index path in ApplyAsync.
        ISyncItem[] items = Enumerable.Range(1, 1005)
            .Select(i => (ISyncItem)Item(i, $"title-{i}", i))
            .ToArray();

        ApplyResult first = await ApplyAsync(store, Request(T1, T1, items) with { FullSync = true });
        first.Updated.Should().Be(0);
        first.Inserted.Should().Be(1005);

        ISyncItem[] updatedItems = Enumerable.Range(1, 1005)
            .Select(i => (ISyncItem)Item(i, $"v2-{i}", i))
            .ToArray();

        ApplyResult second = await ApplyAsync(store, Request(T2, T2, updatedItems));
        second.Updated.Should().Be(1005);
        second.Inserted.Should().Be(0);

        List<Row> rows = await GetRowsAsync(connection, table);
        rows.Should().HaveCount(1005);
        rows[0].Title.Should().Be("v2-1");
        rows[^1].Title.Should().Be("v2-1005");
    }

    [Fact]
    public async Task EnsureMetadata_MigratesLegacySyncRunsSchema()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        // Roll the shared metadata schema back to the legacy shape, with one
        // pre-existing history row that must survive migration untouched.
        var legacyRunId = Guid.NewGuid();
        await using (SqlCommand downgrade = connection.CreateCommand())
        {
            downgrade.CommandText = @"
IF OBJECT_ID(N'[SchemaVersions]', N'U') IS NOT NULL DROP TABLE [SchemaVersions];
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[SyncRuns]') AND name = N'IX_SyncRuns_StartedUtc')
    DROP INDEX [IX_SyncRuns_StartedUtc] ON [SyncRuns];
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'[SyncRuns]') AND name = N'IX_SyncRuns_TableName_StartedUtc')
    DROP INDEX [IX_SyncRuns_TableName_StartedUtc] ON [SyncRuns];
IF COL_LENGTH(N'[SyncRuns]', N'SkippedFields') IS NOT NULL
BEGIN
    ALTER TABLE [SyncRuns] DROP CONSTRAINT [DF_SyncRuns_SkippedFields];
    ALTER TABLE [SyncRuns] DROP COLUMN [SkippedFields];
END
IF COL_LENGTH(N'[SyncRuns]', N'IgnoredFields') IS NOT NULL
BEGIN
    ALTER TABLE [SyncRuns] DROP CONSTRAINT [DF_SyncRuns_IgnoredFields];
    ALTER TABLE [SyncRuns] DROP COLUMN [IgnoredFields];
END
INSERT INTO [SyncRuns]
    ([RunId], [TableName], [Mode], [Status], [ItemsRead], [ItemsUpdated], [ItemsInserted],
     [SoftDeleted], [StartedUtc], [DurationMs])
VALUES (@runId, N'T_LegacyRow', N'Full', N'Completed', 1, 0, 1, 0, SYSUTCDATETIME(), 5);";
            downgrade.Parameters.AddWithValue("@runId", legacyRunId);
            await downgrade.ExecuteNonQueryAsync();
        }

        var store = new SqlSyncStore(connection, "T_LegacyRow", commandTimeoutSeconds: 60);
        await store.EnsureMetadataTableAsync(CancellationToken.None);

        await using SqlCommand verify = connection.CreateCommand();
        verify.CommandText = @"
SELECT
  (SELECT [SkippedFields] FROM [SyncRuns] WHERE [RunId] = @runId),
  (SELECT [IgnoredFields] FROM [SyncRuns] WHERE [RunId] = @runId),
  (SELECT COUNT(*) FROM [SchemaVersions] WHERE [Version] = 1),
  (SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'[SyncRuns]') AND name = N'IX_SyncRuns_StartedUtc'),
  (SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'[SyncRuns]') AND name = N'IX_SyncRuns_TableName_StartedUtc');";
        verify.Parameters.AddWithValue("@runId", legacyRunId);
        await using SqlDataReader reader = await verify.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt32(0).Should().Be(0, "legacy rows get the default skipped-fields count");
        reader.GetInt32(1).Should().Be(0, "legacy rows get the default ignored-fields count");
        reader.GetInt32(2).Should().Be(1, "schema version 1 is stamped");
        reader.GetInt32(3).Should().Be(1, "IX_SyncRuns_StartedUtc is created");
        reader.GetInt32(4).Should().Be(1, "IX_SyncRuns_TableName_StartedUtc is created");
    }

    [Fact]
    public async Task ValidateColumnTypes_MatchingTypesPass_AndDriftThrows()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Drift";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        Func<Task> matching = () => store.ValidateColumnTypesAsync(Columns, CancellationToken.None);
        await matching.Should().NotThrowAsync();

        var drifted = new[] { new SqlColumn("Amount", "[bigint]") };
        Func<Task> drift = () => store.ValidateColumnTypesAsync(drifted, CancellationToken.None);
        await drift.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Schema drift*Amount*existing [decimal]*bigint*");
    }

    [Fact]
    public async Task RecordSyncRun_PersistsSkippedAndIgnoredCounts()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        SqlSyncStore store = await CreateStoreAsync(connection, "T_Counts");

        var runId = Guid.NewGuid();
        await store.RecordSyncRunAsync(
            new SyncRunRecord(
                runId, "T_Counts", "Counts", "Full", "Completed",
                10, 1, 9, 0, T1, T1.AddSeconds(1), 1000, null,
                SkippedFields: 3, IgnoredFields: 2),
            CancellationToken.None);

        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT [SkippedFields], [IgnoredFields] FROM [SyncRuns] WHERE [RunId] = @runId";
        command.Parameters.AddWithValue("@runId", runId);
        await using SqlDataReader reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt32(0).Should().Be(3);
        reader.GetInt32(1).Should().Be(2);
    }

    [Fact]
    public async Task EnsureMetadata_NewerSchemaVersion_WarnsButDoesNotThrow()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        SqlSyncStore store = await CreateStoreAsync(connection, "T_FutureSchema");

        await using (SqlCommand insert = connection.CreateCommand())
        {
            insert.CommandText =
                "INSERT INTO [SchemaVersions] ([Version], [AppliedUtc], [Description]) VALUES (99, SYSUTCDATETIME(), N'future');";
            await insert.ExecuteNonQueryAsync();
        }

        var freshStore = new SqlSyncStore(connection, "T_FutureSchema", commandTimeoutSeconds: 60);
        await freshStore.EnsureMetadataTableAsync(CancellationToken.None);

        await using SqlCommand verify = connection.CreateCommand();
        verify.CommandText = "SELECT COUNT(*) FROM [SchemaVersions] WHERE [Version] = 99";
        Convert.ToInt32(await verify.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(1, "newer schema rows are left untouched");
    }

    [Fact]
    public async Task ReconciliationMismatch_RollsBackRowsAndCheckpoint()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Reconcile";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        // Swallow every INSERT: the staged row never becomes active, so the
        // in-transaction reconciliation invariant must roll everything back.
        await using (SqlCommand trigger = connection.CreateCommand())
        {
            trigger.CommandText = $@"
CREATE TRIGGER [TRG_SwallowInsert_{table}] ON [{table}]
INSTEAD OF INSERT AS BEGIN SET NOCOUNT ON; END;";
            await trigger.ExecuteNonQueryAsync();
        }

        try
        {
            Func<Task> act = () => ApplyAsync(
                store, Request(T1, T1, Item(1, "one", 1m)) with { FullSync = true });
            await act.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*Reconciliation failed*");

            (await GetRowsAsync(connection, table)).Should().BeEmpty();
            (await GetCheckpointAsync(connection, table)).Should().BeNull();
        }
        finally
        {
            await using SqlCommand cleanup = connection.CreateCommand();
            cleanup.CommandText = $"DROP TABLE IF EXISTS [{table}];";
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Apply_WithCancelledToken_RollsBackAndDoesNotAdvanceCheckpoint()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Cancelled";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Func<Task> act = () => store.ApplyAsync(
            Request(T1, T1, Item(1, "one", 1m)) with { FullSync = true }, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        (await GetRowsAsync(connection, table)).Should().BeEmpty();
        (await GetCheckpointAsync(connection, table)).Should().BeNull();
    }

    [Fact]
    public async Task ConcurrentApplyOnSameStore_ThrowsAlreadyInProgress()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_Concurrent";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        var entered = new TaskCompletionSource();
        var gate = new TaskCompletionSource();

        async IAsyncEnumerable<IReadOnlyList<ISyncItem>> BlockingStream()
        {
            entered.TrySetResult();
            await gate.Task;
            yield return new ISyncItem[] { Item(1, "one", 1m) };
        }

        ApplyRequest pagedRequest = Request(T1, T1) with { FullSync = true };
        Task<ApplyResult> first = store.ApplyPagedAsync(pagedRequest, BlockingStream(), CancellationToken.None);
        await entered.Task;

        Func<Task> second = () => ApplyAsync(store, Request(T1, T1, Item(2, "two", 2m)));
        try
        {
            await second.Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("*already in progress*");
        }
        finally
        {
            gate.SetResult(); // never strand the first apply if the assert fails
        }

        await first;

        (await GetRowsAsync(connection, table)).Should().ContainSingle();
        (await GetCheckpointAsync(connection, table)).Should().Be(T1);
    }

    [Fact]
    public async Task EnsureMetadata_ExistingEmptySchemaVersionsTable_GetsVersionRow()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await CreateStoreAsync(connection, "T_PartialMeta");

        // Partial state: SchemaVersions table exists but is empty, and the
        // SyncRuns count columns are missing (forces the migration path).
        await using SqlCommand downgrade = connection.CreateCommand();
        downgrade.CommandText = @"
DROP TABLE IF EXISTS [SchemaVersions];
CREATE TABLE [SchemaVersions]
(
    [Version] int NOT NULL CONSTRAINT [PK_SchemaVersions] PRIMARY KEY,
    [AppliedUtc] datetime2 NOT NULL,
    [Description] nvarchar(400) NULL
);
IF COL_LENGTH(N'[SyncRuns]', N'SkippedFields') IS NOT NULL
BEGIN
    ALTER TABLE [SyncRuns] DROP CONSTRAINT [DF_SyncRuns_SkippedFields];
    ALTER TABLE [SyncRuns] DROP COLUMN [SkippedFields];
END";
        await downgrade.ExecuteNonQueryAsync();

        var store = new SqlSyncStore(connection, "T_PartialMeta", commandTimeoutSeconds: 60);
        await store.EnsureMetadataTableAsync(CancellationToken.None);

        await using SqlCommand verify = connection.CreateCommand();
        verify.CommandText = @"
SELECT COUNT(*) FROM [SchemaVersions] WHERE [Version] = 1";
        Convert.ToInt32(await verify.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(1, "the version row is stamped even when the table pre-existed empty");
    }

    [Fact]
    public async Task ValidateColumnTypes_NarrowerExistingColumn_Throws()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_DriftNarrow";
        SqlSyncStore store = await CreateTableAsync(connection, table);

        // Existing Title is nvarchar(100); resolved wants nvarchar(200).
        var wider = new[] { new SqlColumn("Title", "[nvarchar](200)") };
        Func<Task> act = () => store.ValidateColumnTypesAsync(wider, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Schema drift*Title*narrower*");
    }

    [Fact]
    public async Task AddMissingColumns_AddsSnapshotWhenMissing()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        const string table = "T_NoSnapshot";

        await using (SqlCommand create = connection.CreateCommand())
        {
            create.CommandText = $@"
CREATE TABLE [{table}] ([ID] int NULL, [Title] nvarchar(100) NULL);
INSERT INTO [{table}] ([ID], [Title]) VALUES (7, N'legacy');";
            await create.ExecuteNonQueryAsync();
        }

        var store = new SqlSyncStore(connection, table, commandTimeoutSeconds: 60);
        await store.AddMissingColumnsAsync(Columns, CancellationToken.None);

        await using SqlCommand verify = connection.CreateCommand();
        verify.CommandText = $@"
SELECT
  (SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(@table) AND name = N'Snapshot'),
  (SELECT [SourceItemId] FROM [{table}] WHERE [ID] = 7)";
        verify.Parameters.AddWithValue("@table", $"[{table}]");
        await using SqlDataReader reader = await verify.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt32(0).Should().Be(1, "Snapshot is added additively like other technical columns");
        reader.GetInt32(1).Should().Be(7, "legacy ID backfill still applies");
    }

    [Fact]
    public async Task PooledConnection_ClearPoolReleasesSessionLock()
    {
        _fixture.SkipIfUnavailable();

        string pooledConnectionString =
            new SqlConnectionStringBuilder(_fixture.ConnectionString) { Pooling = true }.ConnectionString;

        // Simulate a failed applock release: clearing the pool and then
        // disposing (the production sequence) destroys the pooled session
        // and must free the lock for the next pooled connection.
        await using (var firstConnection = new SqlConnection(pooledConnectionString))
        {
            await firstConnection.OpenAsync();
            var first = new SqlSyncStore(firstConnection, "T_PooledLock", commandTimeoutSeconds: 60);
            await first.AcquireSyncLockAsync(CancellationToken.None);
            first.ClearConnectionPool();
        }

        await using var secondConnection = new SqlConnection(pooledConnectionString);
        await secondConnection.OpenAsync();
        var second = new SqlSyncStore(secondConnection, "T_PooledLock", commandTimeoutSeconds: 60);
        await second.AcquireSyncLockAsync(CancellationToken.None);
        await second.ReleaseSyncLockAsync(CancellationToken.None);
    }

    [Fact]
    public async Task DeleteExpiredSoftDeleted_RetentionDisabled_ReturnsZero()
    {
        _fixture.SkipIfUnavailable();

        await using var connection = new SqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        SqlSyncStore store = await CreateStoreAsync(connection, "T_RetentionOff");

        (await store.DeleteExpiredSoftDeletedAsync(0, T2, CancellationToken.None)).Should().Be(0);
        (await store.DeleteExpiredSoftDeletedAsync(-5, T2, CancellationToken.None)).Should().Be(0);
    }
}
