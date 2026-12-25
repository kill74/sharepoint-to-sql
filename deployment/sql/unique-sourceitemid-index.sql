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

    Each table is processed in three independent batches guarded by
    TRY/CATCH (T-SQL does not implicitly transactionalize EXEC, so there
    is no per-table rollback). De-duplication keeps, per SourceItemId, the
    row with the latest non-NULL Snapshot (then latest non-NULL SyncRunId,
    then the physically last row) — exact duplicates are resolved
    deterministically. On an unexpected error the script prints FAILED for
    that table and continues; the steps are idempotent, so re-running the
    script after fixing the cause is safe (migrated tables are skipped).
    Note: a failure between step 1 (drop non-unique index) and step 3
    (create unique index) can leave a table without a SourceItemId index —
    re-run to complete the migration.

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

        -- Step 1 (own batch): drop the non-unique index, add the tiebreak column.
        SET @sql =
            N'IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(''' + @quoted + ''') AND name = ''' + @indexName + ''' AND is_unique = 0) '
            +   N'DROP INDEX ' + QUOTENAME(@indexName) + N' ON ' + @quoted + N'; '
            + N'IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(''' + @quoted + ''') AND name = N''__migr_seq'') '
            +   N'ALTER TABLE ' + @quoted + N' ADD [__migr_seq] bigint IDENTITY(1,1) NOT NULL;';
        BEGIN TRY EXEC (@sql); END TRY
        BEGIN CATCH PRINT 'FAILED ' + @quoted + ': ' + ERROR_MESSAGE(); GOTO next_table; END CATCH;

        -- Step 2 (own batch, compiled after the column exists): keep exactly
        -- one row per SourceItemId (latest non-NULL Snapshot, then SyncRunId).
        SET @sql =
            N'WITH ranked AS ('
            +   N'SELECT [__migr_seq], ROW_NUMBER() OVER ('
            +     N'PARTITION BY [SourceItemId] '
            +     N'ORDER BY CASE WHEN [Snapshot] IS NULL THEN 1 ELSE 0 END, [Snapshot] DESC, '
            +              N'CASE WHEN [SyncRunId] IS NULL THEN 1 ELSE 0 END, [SyncRunId] DESC, [__migr_seq] DESC'
            +   N') AS __rn FROM ' + @quoted + N' WHERE [SourceItemId] IS NOT NULL'
            + N') DELETE FROM ' + @quoted + N' WHERE [__migr_seq] IN (SELECT [__migr_seq] FROM ranked WHERE __rn > 1);';
        BEGIN TRY EXEC (@sql); END TRY
        BEGIN CATCH PRINT 'FAILED ' + @quoted + ': ' + ERROR_MESSAGE(); GOTO next_table; END CATCH;

        -- Step 3 (own batch): drop the tiebreak column, create the unique index.
        SET @sql =
            N'IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(''' + @quoted + ''') AND name = N''__migr_seq'') '
            +   N'ALTER TABLE ' + @quoted + N' DROP COLUMN [__migr_seq]; '
            + N'CREATE UNIQUE INDEX ' + QUOTENAME(@indexName) + N' ON ' + @quoted
            +   N' ([SourceItemId]) WHERE [SourceItemId] IS NOT NULL;';
        BEGIN TRY EXEC (@sql); END TRY
        BEGIN CATCH PRINT 'FAILED ' + @quoted + ': ' + ERROR_MESSAGE(); GOTO next_table; END CATCH;

        PRINT 'DONE ' + @quoted;

        next_table:
    END

    FETCH NEXT FROM tables INTO @table;
END

CLOSE tables;
DEALLOCATE tables;

PRINT 'Finished. Re-running is safe: migrated tables are skipped.';
