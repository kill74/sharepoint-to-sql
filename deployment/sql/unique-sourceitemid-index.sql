/*
    SPO2SQL — migrate destination tables to a UNIQUE index on SourceItemId.

    New tables created by current builds already get the unique filtered
    index. This script is for databases created by older builds, whose
    IX_<table>_SourceItemId index is non-unique and which may contain
    duplicate SourceItemId rows.

    For every table registered in [Metadata] the script:
      1. drops the existing non-unique IX_<table>_SourceItemId index,
      2. de-duplicates rows, keeping the row with the latest Snapshot
         (then latest SyncRunId) per SourceItemId; rows with a NULL
         SourceItemId are preserved untouched,
      3. creates UNIQUE INDEX IX_<table>_SourceItemId ... WHERE SourceItemId
         IS NOT NULL (the same index the application creates for new tables).

    Each table runs in its own transaction. If de-duplication cannot resolve
    a table (e.g. exact-duplicate rows sharing Snapshot and SyncRunId), that
    table is rolled back unchanged and the script prints FAILED for it —
    resolve those rows manually and re-run.

    BEFORE RUNNING:
      * Take a full backup (or test on a restored copy first).
      * Run during a maintenance window with SPO2SQL stopped; the script
        rewrites each destination table.
      * Run once per database:  sqlcmd -d <database> -i unique-sourceitemid-index.sql
*/
SET NOCOUNT ON;
SET XACT_ABORT OFF;
-- Required session settings for creating a filtered index.
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

IF OBJECT_ID(N'[Metadata]', N'U') IS NULL
BEGIN
    PRINT 'No [Metadata] table found in this database; nothing to do.';
    RETURN;
END

DECLARE @table sysname;
DECLARE @quoted nvarchar(300);
DECLARE @indexName nvarchar(200);
DECLARE @sql nvarchar(max);

DECLARE tables CURSOR LOCAL FAST_FORWARD FOR
    SELECT [TableName] FROM [Metadata] ORDER BY [TableName];

OPEN tables;
FETCH NEXT FROM tables INTO @table;

WHILE @@FETCH_STATUS = 0
BEGIN
    SET @quoted = QUOTENAME(@table);
    SET @indexName = LEFT('IX_' + @table + '_SourceItemId', 128);

    IF OBJECT_ID(@quoted, N'U') IS NULL
    BEGIN
        PRINT 'SKIP ' + @quoted + ': table not found.';
    END
    ELSE IF EXISTS (
        SELECT 1 FROM sys.indexes
        WHERE object_id = OBJECT_ID(@quoted)
          AND name = @indexName
          AND is_unique = 1)
    BEGIN
        PRINT 'SKIP ' + @quoted + ': unique index already present.';
    END
    ELSE IF COL_LENGTH(@quoted, N'SourceItemId') IS NULL
       OR COL_LENGTH(@quoted, N'Snapshot') IS NULL
       OR COL_LENGTH(@quoted, N'SyncRunId') IS NULL
    BEGIN
        PRINT 'SKIP ' + @quoted + ': technical columns missing; run one sync first, then re-run.';
    END
    ELSE
    BEGIN
        PRINT 'MIGRATING ' + @quoted + ' ...';

        SET @sql =
            N'BEGIN TRY BEGIN TRANSACTION; '
            + N'IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(''' + @quoted + ''') AND name = ''' + @indexName + ''' AND is_unique = 0) '
            +   N'DROP INDEX ' + QUOTENAME(@indexName) + ' ON ' + @quoted + N'; '
            + N'IF OBJECT_ID(''tempdb..#keep'') IS NOT NULL DROP TABLE #keep; '
            + N'SELECT * INTO #keep FROM ' + @quoted + N' WHERE [SourceItemId] IS NULL; '
            + N'INSERT INTO #keep SELECT k.* FROM ' + @quoted + N' k '
            +   N'WHERE k.[SourceItemId] IS NOT NULL AND NOT EXISTS ('
            +     N'SELECT 1 FROM ' + @quoted + N' o WHERE o.[SourceItemId] = k.[SourceItemId] '
            +     N'AND (o.[Snapshot] > k.[Snapshot] '
            +          N'OR (o.[Snapshot] = k.[Snapshot] AND o.[SyncRunId] > k.[SyncRunId]))); '
            + N'DELETE FROM ' + @quoted + N'; '
            + N'INSERT INTO ' + @quoted + N' SELECT * FROM #keep; '
            + N'DROP TABLE #keep; '
            + N'CREATE UNIQUE INDEX ' + QUOTENAME(@indexName) + N' ON ' + @quoted
            +   N' ([SourceItemId]) WHERE [SourceItemId] IS NOT NULL; '
            + N'COMMIT TRANSACTION; '
            + N'PRINT ''DONE ' + @quoted + '''; '
            + N'END TRY '
            + N'BEGIN CATCH '
            +   N'IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION; '
            +   N'PRINT ''FAILED ' + @quoted + ': '' + ERROR_MESSAGE(); '
            + N'END CATCH;';

        EXEC (@sql);
    END

    FETCH NEXT FROM tables INTO @table;
END

CLOSE tables;
DEALLOCATE tables;

PRINT 'Finished. Re-running is safe: migrated tables are skipped.';
