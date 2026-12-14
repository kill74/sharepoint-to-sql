# Performance notes

## Where the time goes

SPO2SQL is **I/O-bound**, not CPU-bound. A sync run spends its time in:

1. SharePoint Online CSOM calls (`ClientContext.ExecuteQueryAsync`), one per paged read.
2. `SqlBulkCopy` writes to SQL Server.
3. SQL schema/metadata queries on first run or when new columns appear.

The managed computation between those calls — field value conversion and row
materialization — is comparatively cheap. A native (C++/P-Invoke) implementation
of those conversions would have to marshal SharePoint objects
(`FieldUserValue`, `FieldLookupValue`, `ContentTypeId`, ...) across the managed/
native boundary **once per field per row**. That marshalling cost outweighs the
work being performed, so a C++ hot path would make the tool slower, not faster.

WinRT / C++/CLI are Windows-only and are not an option for the Linux build/test
environment. P/Invoke to a native `.so` is possible but, for the reasons above,
is not worth the deployment complexity here.

If profiling ever shows CPU-bound work dominating, the right next step is to
profile with `dotnet-trace` / `dotnet-counters` first and only then port the
specific hot method that actually shows up.

## Optimizations applied

- **`Sql:BatchSize` default raised from 80 to 500** (`SqlOptions`,
  `SyncSettings`, `appsettings.json`), used as the shared fallback for the
  SharePoint page size (`Sql:SharePointPageSize`) and the `SqlBulkCopy` batch
  size (`Sql:SqlBulkCopyBatchSize`), which are tuned independently. Larger
  pages cut CSOM round trips; larger bulk batches cut flush overhead.
- **Flattened column/field mappings** in `SQLInteraction.BuildColumns` into a
  contiguous array reused by every row, instead of re-enumerating
  `FNDictionary` for each row.
- **Reused a single value buffer** in `ListItemDataReader` (the forward-only
  `IDataReader` feeding `SqlBulkCopy`), avoiding a fresh `object[]` per row.
- **Removed per-row LINQ iterator allocations** in `ConvertFieldValue`:
  multi-value user/lookup fields are joined with a `StringBuilder` loop instead
  of `Select` + `string.Join`.
- **Batched the schema-evolution lookup** in `AddMissingColumnsAsync`: all
  existing column names are read with one `sys.columns` query (shared with
  the drift check) instead of one `COUNT(*)` per column, removing N-1 SQL
  round trips on wide lists.
- **`Application:MaxParallelLists` default raised from 4 to 8.** Independent
  lists are synchronized in parallel; the existing retry policy absorbs
  SharePoint throttling (HTTP 429) if the tenant pushes back.
- **`SqlBulkCopy` now consumes a forward-only `IDataReader`** instead of a fully
  materialized `DataTable`. The `DataTable` duplicated every item's field values
  in memory right before the write; the reader converts one row at a time. Peak
  memory during the bulk-copy phase is now roughly one row instead of the whole
  list.
- **SharePoint site metadata cached per site URL.** Every list still uses its own
  `ClientContext` (CSOM contexts are not thread-safe), but only the first list
  pointing at a site pays the extra `Load(web, Title/Url)` round trip. With 8
  concurrent lists on one site this removes 7 redundant server calls.

- **SharePoint reads request only mapped fields.** The paging query carries a
  CAML `ViewFields` projection (intersected with the list's real fields) and an
  explicit `RowLimit` on both full and incremental reads, instead of fetching
  every field of every item and filtering afterwards.
- **Pages stream into staging.** Items are bulk-copied page-by-page inside the
  apply transaction (upsert once at the end) rather than materialised
  whole-list in memory first; memory is bounded by one page plus staging.
- **Per-request retry.** SharePoint pages and metadata loads retry in place
  (honouring `Retry-After`); a transient failure on page N no longer re-reads
  pages 0..N-1. The SQL apply retries wholesale on transient SQL errors.
- **Auth token cache per site**, config-parse caching, an ensured-schema cache
  (skips `sys.columns`/index re-checks per list per run), a `#staging` index
  for batches over 1000 rows, and a unique filtered index on `SourceItemId`
  for new tables.

- **Microsoft Graph**: evaluated in a spike and not adopted — the prototype
  was removed (see `docs/GRAPH-SPIKE.md` for the decision record). Revisit only
  if a live-tenant benchmark shows the CSOM read dominating after the
  optimizations above.

## Further tuning knobs (no code change required)

- `Application:MaxParallelLists` (default 8): raise for many small lists; lower
  for a few very large ones to avoid throttling SharePoint.
- `SharePoint:TimeoutSeconds` / `MaxRetries` / `InitialRetryDelayMs`: tune for
  tenant throttling behaviour.
- SQL Server memory and max degree of parallelism are server-side settings; set
  them based on the instance's workload rather than in the client.

## Open probe: CSOM context retention (unverified)

Each list uses one long-lived `ClientContext` for all its pages, and CSOM
retains loaded object trees. Whether that retention grows memory linearly
with list size on very large lists (~1M items) is **not verified** — it needs
a live-tenant run against a large list while watching retained heap
(`dotnet-counters monitor System.Runtime` / `dotnet-gcdump`). If retained
size grows with pages read, the fix is to recreate the context periodically
(e.g. every N pages) — do not change this blind; measure first.
