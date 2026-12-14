/*
    SPO2SQL — operator monitoring queries.

    Run these against the destination database (read-only) to check sync
    freshness, recent failures, and row-count reconciliation. They are also
    the queries referenced by docs/OPERATIONS.md alerting guidance.
*/

-- 1. Checkpoint freshness (primary alert):
--    Alert when AgeHours exceeds ~2x your sync interval for any expected table.
SELECT
    [TableName],
    [LastRefreshDate],
    DATEDIFF(HOUR, [LastRefreshDate], SYSUTCDATETIME()) AS AgeHours
FROM [Metadata]
ORDER BY [LastRefreshDate];

-- 2. Recent runs (successes and failures):
SELECT TOP 50
    [StartedUtc], [TableName], [Mode], [Status],
    [ItemsRead], [ItemsUpdated], [ItemsInserted], [SoftDeleted],
    [DurationMs], [Error]
FROM [SyncRuns]
ORDER BY [StartedUtc] DESC;

-- 3. Failures in the last 24 hours (alert on any row):
SELECT
    [StartedUtc], [TableName], [Mode], [ItemsRead], [DurationMs], [Error]
FROM [SyncRuns]
WHERE [Status] = 'Failed'
  AND [StartedUtc] >= DATEADD(HOUR, -24, SYSUTCDATETIME())
ORDER BY [StartedUtc] DESC;

-- 4. Tables with no successful run inside their expected window:
--    Adjust the threshold to your schedule (e.g. 25h for a daily sync).
SELECT
    m.[TableName],
    m.[LastRefreshDate],
    DATEDIFF(HOUR, m.[LastRefreshDate], SYSUTCDATETIME()) AS AgeHours
FROM [Metadata] m
WHERE NOT EXISTS (
    SELECT 1
    FROM [SyncRuns] s
    WHERE s.[TableName] = m.[TableName]
      AND s.[Status] = 'Completed'
      AND s.[StartedUtc] >= DATEADD(HOUR, -25, SYSUTCDATETIME())
)
ORDER BY m.[LastRefreshDate];

-- 5. Active row counts per destination table (reconciliation spot-checks
--    against the SharePoint list totals; dynamic SQL is generated on the fly
--    by operators in SSMS — this static form covers [Metadata]-only checks):
SELECT
    m.[TableName],
    m.[LastRefreshDate],
    (SELECT TOP 1 s.[ItemsRead]
     FROM [SyncRuns] s
     WHERE s.[TableName] = m.[TableName] AND s.[Mode] = 'Full'
     ORDER BY s.[StartedUtc] DESC) AS LastFullSyncItemsRead
FROM [Metadata] m
ORDER BY m.[TableName];
