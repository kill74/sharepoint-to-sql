# Changelog

All notable changes to SPO2SQL are documented here. The release workflow
publishes notes generated from pull requests for each tag; this file keeps a
curated summary.

## [Unreleased]

- Bug-hunt fixes (swarm audit): full-sync reads with no column mapping now pin
  `OrderBy ID` so position-token paging cannot skip items (a skipped item in a
  full sync would otherwise be soft-deleted as if absent); `double`/`string`
  values destined for `[decimal]`/`[money]` columns are now coerced instead of
  reaching `SqlBulkCopy` with a contradicting runtime type; a trailing
  valueless `--Section:Key` switch fails closed instead of silently running a
  real sync when `--Application:ValidateOnly` was intended; a failed sync-lock
  release now destroys the pooled session instead of returning a locked
  session to the pool; connection-string masking parses with the SQL builder
  so a value containing `Server=` can no longer leak a fragment into the
  startup log; a lone legacy `SQL_CONNECTION_STRING` env var now warns instead
  of being silently ignored.
- Dependency hygiene: `CentralPackageTransitivePinningEnabled` keeps CPM
  packages (e.g. `Microsoft.Extensions.Options`) at the pinned version across
  all lock files, removing a resolved-below-requested inconsistency;
  `CONTRIBUTING.md` documents the `--force-evaluate` lock-file regeneration
  required before merging Dependabot NuGet PRs.
- Final pre-publication audit fixes: clock-skew safety overlap on the
  incremental watermark; schema-lock release failures now destroy the pooled
  session; mixed success + lock-held runs exit correctly (already-running
  only when nothing succeeded); post-commit purges can no longer flip a
  committed run's exit code; lock-held retries write no false `Failed`
  history; failure metrics carry real item counts and the effective mode;
  bounded, dispose-safe token acquisition; `--contentroot` accepted by
  switch validation; webhook client no longer follows redirects.
- Performance: legacy-ID backfill no longer full-scans steady-state tables
  (filtered-index gate); retention purge uses a filtered index with two
  sargable batched deletes; health checks, validation and sync share one
  `SPOUser` (one Entra token acquisition per run).

## [2.2.0] — 2026-12-14

### Production readiness

- Fail-closed configuration: removed the hard-coded tenant fallback
  (`bringglobal.sharepoint.com`) from `appsettings.json` and `Context`;
  shipped `XmlConfig/UserConfig.sample.xml`; startup semantic validation of
  the legacy XML (missing paths, duplicate/technical destination columns).
- `--list=<name>` single-list canary runs; `--validate-only` now also verifies
  mapped fields exist on each list (and are not Computed), with no writes.
- No silent data loss: unresolvable mapped field types now fail the list
  instead of being skipped; schema-drift detection on existing tables;
  in-transaction reconciliation invariant (staged vs active `SourceItemId`
  sets) rolls back on divergence; build/setup failures now write a `SyncRuns`
  history row.
- Authentication hardening: legacy username/password requires the explicit
  `Application:AllowLegacyAuthentication=true` opt-in; optional passwordless
  SQL authentication via `Sql:UseAzureIdentity` (Entra ID /
  `DefaultAzureCredential` through a single connection factory).
- Alerting/observability: failure webhook (`Application:AlertWebhookUrl`,
  secrets-free payload, never masks the outcome), `spo2sql.lists.failed`
  counter + failure durations, `spo2sql.checkpoint.age` freshness gauge,
  explicit telemetry flush on exit, sample Prometheus rules and monitoring
  SQL under `deployment/`.
- Exit code 5 ("already running") when another invocation holds a list lock,
  instead of a misleading partial failure.
- Metadata schema v1: `SchemaVersions` table, `SyncRuns.SkippedFields` /
  `IgnoredFields` counts, `IX_SyncRuns_StartedUtc` and
  `IX_SyncRuns_TableName_StartedUtc` indexes (auto-migrated additively),
  batched `SyncRuns` retention purge, optional `Sql:ApplyCommandTimeoutSeconds`.
- Opt-in live SharePoint smoke tests (`tests/SPO2SQL.LiveTests`, weekly CI
  when tenant secrets are configured).
- Full audit pass (4-agent swarm + verification): empty `--list` can no longer
  widen to a full sync; lock-held lists no longer write false `Failed` history
  or failure metrics and are counted correctly in the summary; fixed a
  `StopAsync` race that could stamp exit 1 on a successful sync; post-commit
  retention cancellation no longer flips a committed list to Failed; duplicate
  XML list/column entries are startup errors instead of silent overwrites;
  health-check cancellation propagates as cancellation (not exit 3);
  applock release failures destroy the pooled session instead of leaking the
  lock; `SPOUser` token waits are bounded (120s) and disposal defers to
  in-flight acquisitions; Entra policy now correctly rejects
  `Integrated Security`/credential-bearing strings (property-value checks,
  not `ContainsKey`, which is true for unset canonical keys) and the factory
  strips `Integrated Security`; schema-version row is stamped on upgraded
  databases too; drift detection also catches narrower lengths/precisions;
  duplicate-entry, punctuation-only-name, and CSOM-vs-shutdown timeout
  validation.
- Performance: incremental reconciliation no longer computes the discarded
  full-target anti-join; staging index is created before dedupe;
  `SyncRuns` purge runs once per run (not per list) with 2000-row retention
  batches via a shared batched-delete helper; legacy-ID backfill probes
  before updating; drift catalog snapshot is reused by schema evolution
  (one `sys.columns` query); per-page reader construction is O(fields);
  SharePoint token locks are per-scope.
- Cleanup: removed test-only CAML builders, dead `HealthChecker` verbosity
  and `ValidateListAccessAsync`, dead store accessors, `SPOList.CAMLQuery`,
  write-only `SPOUser` credential fields, dead credential getters,
  `AverageTimePerItem`, `RetryPolicy.ToString`, unused usings/packages
  (`Logging.Debug` everywhere, duplicate `Bcl.Cryptography` references outside Core, `NSubstitute` in Console.Tests),
  duplicate `TargetFramework` declarations, the shipped
  `appsettings.Development.json`, and tracked IDE files; central packages
  are the single version source (no `NU1603` suppression). CI gate fails
  closed on missing coverage packages; Docker base images and the SQL test
  image are digest-pinned; releases are idempotent with a numeric
  `FileVersion` derived from the tag.

- Interactive terminal progress (spinner + per-list progress bar) when stdout
  is a TTY and JSON logging is off; scheduled/redirected runs unchanged.

### Platform / cleanup

- Removed dead code: `SPOtoSQL-Snapshots/`, the unwired Microsoft Graph
  prototype, synchronous `RetryPolicy` overloads, and unused public APIs
  (`SPOList.BuildAsync`/`ItemCollection`/`GetItemById`/`PrintItemProperties`,
  `Context.GetAllListsAsync`, two CAML builders, `CredentialManager.RegisterProvider`,
  the two-argument `SPOUser` token overload).
- Central package management (`Directory.Packages.props`, versions aligned to
  10.0.16; `Microsoft.NET.Test.Sdk` 18.13.0).
- CI/release supply chain: GitHub Actions pinned by commit SHA, least-privilege
  workflow permissions, per-assembly coverage ratchet (Core 25%, Console 15%),
  release version stamped from the tag, `linux-arm64` bundles, SHA256SUMS,
  SPDX SBOM per bundle, and Sigstore build-provenance attestation.
- Deployment: hardened systemd unit, `Dockerfile`, Windows scheduled-task
  installer script, animated `docs/assets/demo.gif`
  (`python3 tools/make-demo-gif.py` regenerates it).

## [2.1.0]

### Platform

- Upgraded from .NET 8 (end of life) to **.NET 10 LTS**: target framework,
  `global.json`, `Microsoft.Extensions.*` 10.0, CI/GitLab SDK images.
  Certificate loading switched to `X509CertificateLoader`.
- Migrated the console host to `HostApplicationBuilder`.

### Performance

- SharePoint reads now request only mapped fields (`ViewFields`), including
  the incremental path, which also gained an explicit `RowLimit`.
- List items stream page-by-page into SQL staging inside the apply
  transaction instead of being materialised whole-list in memory.
- Per-page SharePoint retry (no more re-reading from page 0), `Retry-After`
  honoured, per-scope auth token cache, decoupled
  `SharePointPageSize`/`SqlBulkCopyBatchSize`, staging index for large
  batches, removed redundant upsert count query, config-parse and
  ensured-schema caching, metadata fast path, parallel health checks.

### Production readiness

- Distinct exit codes (0 success, 1 generic, 2 configuration, 3 health
  check, 4 partial failure) with a per-run list summary.
- `--validate-only` pre-flight mode (options, XML, certificate, health,
  list access) with no writes.
- Fail-fast legacy XML validation at startup; certificate expiry and
  Tenant/Client GUID validation.
- `SyncRuns` history table (one row per list per run).
- Optional soft-delete retention (`Sql:SoftDeleteRetentionDays`).
- Unique filtered index on `SourceItemId` for new tables, plus
  `deployment/sql/unique-sourceitemid-index.sql` migration for existing ones.
- JSON console logging option; OpenTelemetry console export off by default;
  configurable graceful-shutdown timeout (default 300s).
- SQL transient-error retry around the apply phase (deadlocks, timeouts,
  Azure transient faults).
- Removed the unused data-quality backfill routines (hardcoded tenant
  lists, wrote back to SharePoint, never invoked).
- CI: coverage ratchet gate (7%), Dependabot, release workflow publishing
  per-RID bundles on tags; deployment samples (`deployment/`) and an
  operations runbook (`docs/OPERATIONS.md`).
