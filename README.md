<div align="center">

<img src="docs/assets/logo.svg" alt="SPO2SQL logo" width="96" />

# SPO2SQL

**SharePoint Online lists, replicated to SQL Server.**

Streaming · Transactional · Checkpointed sync for unattended scheduled runs —
incremental watermarks, safe schema evolution, app-only authentication, and
exit codes your scheduler can alert on.

<p>
  <a href="https://github.com/kill74/sharepoint-to-sql/actions/workflows/ci.yml"><img alt="CI" src="https://github.com/kill74/sharepoint-to-sql/actions/workflows/ci.yml/badge.svg" /></a>
  <a href="https://github.com/kill74/sharepoint-to-sql/actions/workflows/codeql.yml"><img alt="CodeQL" src="https://github.com/kill74/sharepoint-to-sql/actions/workflows/codeql.yml/badge.svg" /></a>
  <a href="https://dotnet.microsoft.com/"><img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&amp;logoColor=white" /></a>
  <a href="LICENSE"><img alt="License: MIT" src="https://img.shields.io/badge/license-MIT-blue.svg" /></a>
  <a href="https://github.com/kill74/sharepoint-to-sql/releases"><img alt="Release" src="https://img.shields.io/github/v/release/kill74/sharepoint-to-sql" /></a>
  <a href="https://kill74.github.io/sharepoint-to-sql/"><img alt="Docs" src="https://img.shields.io/badge/docs-online-brightgreen" /></a>
</p>

<p>
  <a href="https://kill74.github.io/sharepoint-to-sql/"><strong>Documentation site</strong></a> ·
  <a href="https://github.com/kill74/sharepoint-to-sql/releases">Releases</a> ·
  <a href="CHANGELOG.md">Changelog</a> ·
  <a href="docs/OPERATIONS.md">Operations runbook</a> ·
  <a href="CONTRIBUTING.md">Contributing</a> ·
  <a href="https://github.com/kill74/sharepoint-to-sql/stargazers">★ Star</a>
</p>

<img src="docs/assets/demo.gif" alt="Animated SPO2SQL terminal run: --validate-only pre-flight, then an incremental sync of three lists into SQL Server, exit 0" width="760" />

</div>

SPO2SQL is a .NET console job (run-to-completion, not a daemon) that replicates
SharePoint Online list data into SQL Server on a schedule. It is built for
unattended execution: configuration is validated at startup, every remote call
is asynchronous and cancellation-aware, and the process exit code is the
contract with your scheduler.

**Guarantees**

- **No silent data loss.** Each list's checkpoint commits in the same SQL
  transaction as its data; failed or cancelled runs leave the previous
  checkpoint intact. Unresolvable field types fail the list — nothing is
  skipped quietly. A pre-commit reconciliation check (staged vs. active IDs)
  rolls the whole apply back on any divergence.
- **Idempotent writes.** Items are staged and upserted by source item ID, so a
  batch can be replayed without duplicates.
- **Safe schema evolution.** Destination tables are created on first run and
  extended additively; existing columns, types and rows are never altered.
  Type drift is detected at startup and fails fast with a clear message.

---

## Contents

- [Quick start](#quick-start)
- [Capabilities](#capabilities)
- [Architecture](#architecture)
- [Configuration](#configuration)
- [Authentication](#authentication)
- [Synchronization model](#synchronization-model)
- [Observability](#observability)
- [Testing](#testing)
- [CI/CD & releases](#cicd--releases)
- [Security](#security)
- [Known limitations](#known-limitations)
- [Contributing](#contributing)
- [License](#license)

---

## Quick start

**Prerequisites:** .NET 10 runtime (or Docker), network access to the
SharePoint site, and a SQL Server login with `CREATE TABLE` / `ALTER` rights
on the destination database.

```bash
# 1. Get it — release binary (linux-x64 / linux-arm64 / win-x64, framework-dependent)
#    from https://github.com/kill74/sharepoint-to-sql/releases, or Docker:
docker build -t spo2sql:local .
#    (Run the steps below from the extracted release folder; from a source
#    clone the sample is at src/SPO2SQL.Console/XmlConfig/ and the built
#    binary under src/SPO2SQL.Console/bin/Release/net10.0/.)
#    Docker: docker run --rm --env-file spo2sql.env \
#              -v "$PWD/XmlConfig:/app/XmlConfig:ro" spo2sql:local --validate-only

# 2. Configure — env file (see deployment/environment.example), then mappings:
cp XmlConfig/UserConfig.sample.xml XmlConfig/UserConfig.xml   # edit: real lists, drop ignore="true"

# 3. Pre-flight — validates options, XML, cert, health and list access. Writes nothing.
./SPO2SQL.Console --validate-only

# 4. Sync (one list canary: --list=<name>), then schedule it (systemd timer /
#    Task Scheduler / CronJob — see docs/OPERATIONS.md).
./SPO2SQL.Console
# Sync summary: 12/12 list(s) succeeded, 0 failed, 0 already running (skipped).
```

Exit codes: `0` success · `1` generic failure/cancellation · `2` configuration
invalid · `3` health-check failure · `4` partial failure (some lists failed,
the rest committed) · `5` already running (another invocation holds a list lock).

**Build from source:**

```bash
dotnet restore SPO2SQL.sln
dotnet build SPO2SQL.sln --no-restore -warnaserror
dotnet test SPO2SQL.sln --no-build --no-restore \
  --filter "FullyQualifiedName!~IntegrationTests&FullyQualifiedName!~LiveTests"
dotnet format SPO2SQL.sln --verify-no-changes --no-restore
```

---

## Capabilities

| Area | Behaviour |
| --- | --- |
| Synchronization | Full and incremental runs. Incremental runs query `Modified >=` a persisted UTC watermark captured at run start, so changes during the run are picked up next time. |
| Consistency | Per-list checkpoint in the same transaction as the data; full runs reconcile deletions via soft deletes and verify staged/active ID sets before commit. Empty-source full syncs refuse to wipe a non-empty target unless explicitly allowed. |
| Concurrency | Lists sync in parallel (`Application:MaxParallelLists`, default 8). A session-scoped SQL application lock serializes runs of the same list across processes/hosts. |
| Schema management | Tables created on first run, extended additively. Tool-managed columns: `Snapshot`, `SourceItemId`, `IsDeleted`, `DeletedUtc`, `SyncRunId`. Drift (type/length/precision) fails fast; metadata schema is versioned (`SchemaVersions`) and auto-migrated. |
| Mapping | Per-list and per-column rules (include/exclude, destination names, SQL types) from the legacy XML file — semantically validated at startup, duplicates rejected. Ships as `XmlConfig/UserConfig.sample.xml`. |
| Resilience | Per-page SharePoint retry honouring `Retry-After`; wholesale SQL retry on transient faults (deadlocks, Azure transients); cancellation rolls back cleanly and never advances the checkpoint. |
| Authentication | Certificate app-only (recommended; MFA/Conditional Access safe). Legacy username/password is **blocked by default** (`Application:AllowLegacyAuthentication`). SQL supports Entra ID passwordless auth (`Sql:UseAzureIdentity`). |
| Operations | `--validate-only` pre-flight (incl. mapped-field existence), `--list=<name>` canary, startup health checks, per-list `SyncRuns` history (incl. build failures), structured JSON logging, OpenTelemetry, failure webhook alerts. |

---

## Architecture

```mermaid
flowchart LR
    A[Host / Program.cs] --> B[Options validation<br/>IOptions&lt;T&gt;]
    B --> C[SyncSettings<br/>immutable snapshot]
    C --> D[Application<br/>BackgroundService]
    D --> E[HealthChecker]
    D --> F[RefreshSQLLists<br/>orchestration]
    F --> G[SPOUser<br/>MSAL authentication]
    F --> H[SPOList<br/>paged CSOM reads]
    F --> I[SQLInteraction<br/>field mapping + schema]
    I --> J[SqlSyncStore<br/>staging, upsert, checkpoint, lock]
    J --> K[(SQL Server)]
```

The host owns configuration, DI, logging and exit-status policy. `SPO2SQL.Core`
owns SharePoint, SQL, credential and mapping logic, receives one immutable
`SyncSettings` snapshot, and never reads global configuration.

```text
src/
  SPO2SQL.Console/             Host, options, startup, health checks, CLI, alerts
    XmlConfig/UserConfig.sample.xml   Copy-to-deploy list mapping template
  SPO2SQL.Core/
    Configuration/             SyncSettings snapshot for the pipeline
    Security/                  Credential providers (env, DPAPI, configured)
    SharePoint/                MSAL auth, paged CSOM reads, retry, CAML, health
    Logging/                   Static logger bridge to Microsoft.Extensions.Logging
    SqlServer/                 Schema + drift, staging apply, checkpoint, applock
    Telemetry/                 OpenTelemetry meter/gauge and activity source
    XmlConfig/                 Legacy list/column mapping reader + validation
tests/
  SPO2SQL.Core.Tests/          Core unit tests
  SPO2SQL.Console.Tests/       Options, switches, policy and exit-code tests
  SPO2SQL.IntegrationTests/    SQL Server integration tests (opt-in, Docker-backed)
  SPO2SQL.LiveTests/           Live SharePoint smoke tests (opt-in, weekly CI)
deployment/                    systemd timer/service, Windows installer, SQL, alerts
docs/                          Runbook, security guide, configuration, performance
tools/make-demo-gif.py         Regenerates docs/assets/demo.gif
```

| Concern | Library |
| --- | --- |
| SharePoint access | `Microsoft.SharePointOnline.CSOM` |
| Authentication | `Microsoft.Identity.Client` (MSAL), `Azure.Identity` (SQL Entra) |
| SQL access | `Microsoft.Data.SqlClient` |
| Hosting / logging | `Microsoft.Extensions.*` 10.0 (targets `net10.0`) |
| Telemetry | OpenTelemetry (OTLP/console exporters) |
| Testing | xUnit, FluentAssertions, NSubstitute, coverlet |

Package versions are centralized in `Directory.Packages.props` (CPM).

---

## Configuration

Resolved in order (later wins): `appsettings.json` →
`appsettings.{Environment}.json` → user secrets (Development only) →
environment variables → `SPO2SQL_`-prefixed variables → command line.
Secrets belong in user secrets or `SPO2SQL_`-prefixed environment variables —
never in `appsettings.json` (`src/SPO2SQL.Console/secrets.json.template`
lists every key with placeholders).

```bash
export SPO2SQL_SharePoint__TenantId="..."
export SPO2SQL_SharePoint__ClientId="..."
export SPO2SQL_SharePoint__CertificatePath="/secure/spo2sql.pfx"
export SPO2SQL_Sql__ConnectionString="Server=...;Encrypt=true;TrustServerCertificate=false;"
```

Key settings (full list: `deployment/environment.example` and the `*Options`
classes in `src/SPO2SQL.Console/Configuration/`):

| Setting | Default | Purpose |
| --- | --- | --- |
| `Application:DailyMode` | `true` | Incremental (`true`) vs full + reconciliation (`false`) |
| `Application:MaxParallelLists` | `8` | Parallel list syncs (1–16) |
| `Application:AllowLegacyAuthentication` | `false` | Explicit opt-in for username/password auth |
| `Application:AlertWebhookUrl` | — | POSTed on any non-zero outcome (JSON, no secrets) |
| `Application:JsonConsoleLogging` | `false` | Single-line JSON logs for shippers/SIEM |
| `Sql:UseAzureIdentity` | `false` | Entra ID (passwordless) SQL authentication |
| `Sql:EnforceEncryption` | `true` | Require `Encrypt=true`, `TrustServerCertificate=false` |
| `Sql:SoftDeleteRetentionDays` | `0` (off) | Hard-delete expired soft-deletes + old `SyncRuns` history |
| `Sql:SharePointPageSize` / `Sql:SqlBulkCopyBatchSize` | fallback `BatchSize` (500) | Tune CSOM paging and bulk-copy independently |

On Windows, `--setup-secrets` stores legacy credentials in the current user's
DPAPI-protected store. List/column mappings come from the XML at
`Application:LegacyConfigPath` (default `XmlConfig/UserConfig.xml`, next to the
executable); a missing or invalid file is a startup configuration error.

---

## Authentication

| Mode | When | Configuration |
| --- | --- | --- |
| **App-only certificate** (recommended) | Unattended jobs; MFA/Conditional Access tenants | `SharePoint:TenantId`, `ClientId`, `CertificatePath` (+ optional password) |
| Username/password (ROPC) | Legacy tenants only — blocked by MFA | `SharePoint:Username`, `Password` **and** `Application:AllowLegacyAuthentication=true` |

App-only tokens are scoped per tenant host (`{scheme}://{host}/.default`),
cached, renewed before expiry, and acquired under per-scope locks. Certificate
loadability, validity window and private key are validated at startup; expiry
within 30 days warns.

For SQL, keep encryption enforced (`Sql:EnforceEncryption`) or go passwordless
with `Sql:UseAzureIdentity=true` + a credential-free connection string
(Entra tokens via `DefaultAzureCredential`: managed/workload identity, Azure
CLI). Startup rejects password-bearing strings in that mode.

---

## Synchronization model

Each list syncs independently, in its own transaction:

1. **Checkpoint** — last successful watermark is read from `Metadata`.
2. **Read** — full enumeration, or incremental `Modified` in
   `[watermark, run-start]`; only mapped fields are requested (`ViewFields`),
   paged (`Sql:SharePointPageSize`).
3. **Map** — SharePoint fields → destination columns/types per XML; unknown
   types and drift fail the list before any write.
4. **Stage** — pages stream into a temp staging table inside the transaction
   (bounded memory; index + dedupe for large batches).
5. **Apply** — set-based upsert by `SourceItemId`; full runs soft-delete
   missing rows; reconciliation verifies staged ≡ active before commit.
6. **Commit** — data **and checkpoint** commit together. One `SyncRuns`
   history row per list per run records counts, duration and outcome
   (including build/setup failures).

Properties: explicit paging (large lists are never truncated); additive-only
schema evolution; empty full reads refuse to wipe non-empty targets;
cancellation rolls back without advancing the checkpoint.

> Design note: the apply transaction spans the SharePoint read (staging), so a
> transient SQL failure near the end re-reads the list on retry. That is the
> deliberate price of single-transaction atomicity — see
> `docs/PERFORMANCE.md` before changing it.

---

## Observability

- **Logs** — `Microsoft.Extensions.Logging`; JSON mode
  (`Application:JsonConsoleLogging`) for shippers. Secrets are masked
  (connection strings show server/database only).
- **Terminal progress** — on an interactive terminal (not when output is
  redirected or JSON logging is on) the sync shows a spinner +
  `Syncing {list}… Progress [████] %` line, cleared before the summary.
  Scheduled/journal runs are unaffected.
- **Metrics** — OpenTelemetry meter `SPO2SQL`: `spo2sql.lists.synced/failed`,
  `spo2sql.items.*`, `spo2sql.sync.duration`, and the
  `spo2sql.checkpoint.age` gauge (the primary freshness signal).
- **Traces** — `SPO2SQL` activity source: per-list sync, SharePoint read, SQL apply.
- **Export** — OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set; console export
  is development-only (`Application:EnableConsoleTelemetry`). Telemetry is
  flushed on shutdown — this process is short-lived.
- **Alerts** — `Application:AlertWebhookUrl` POSTs
  `{app, exitCode, message, timestampUtc}` on any non-zero outcome
  (best-effort, 10s timeout, never masks the exit code). Sample Prometheus
  rules: `deployment/alerts/prometheus-rules.yaml`; SQL freshness/failure
  queries: `deployment/sql/monitoring-queries.sql`, `docs/OPERATIONS.md`.

---

## Testing

| Suite | Command | Scope |
| --- | --- | --- |
| Unit | `dotnet test SPO2SQL.sln --filter "FullyQualifiedName!~IntegrationTests&FullyQualifiedName!~LiveTests"` | Mapping, CAML, retry, options/switches/policy, reader conversion, metrics, alerts |
| SQL integration | `SPO2SQL_TEST_SQL_CONNECTION=... dotnet test tests/SPO2SQL.IntegrationTests` | Upsert, checkpoint atomicity, rollback (incl. reconciliation + cancellation), locking, drift, migration, retention |
| Live SharePoint (opt-in) | `dotnet test tests/SPO2SQL.LiveTests` with `SPO2SQL_LIVE_SP_*` env | Real-tenant auth token + metadata/first-page read; weekly CI when secrets are configured |

```bash
docker run -d --name spo2sql-sql -e ACCEPT_EULA=Y \
  -e MSSQL_SA_PASSWORD='YourStrong!Passw0rd' -p 1433:1433 \
  mcr.microsoft.com/mssql/server:2022-latest@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff
export SPO2SQL_TEST_SQL_CONNECTION="Server=localhost,1433;Database=master;User Id=sa;Password=YourStrong!Passw0rd;TrustServerCertificate=true"
dotnet test tests/SPO2SQL.IntegrationTests
```

Integration/live suites fail loudly without configuration — never silently
green. CI gates on build (warnings-as-errors), formatting, unit tests with a
per-assembly coverage ratchet (Core ≥25%, Console ≥15%), NuGet audit, SQL
integration, and CodeQL.

---

## CI/CD & releases

- **GitHub Actions** (SHA-pinned, least-privilege permissions): build+test on
  Linux/Windows, SQL Server integration job, CodeQL (`security-extended`),
  weekly live-tenant smoke run (opt-in), Dependabot (NuGet, Actions, Docker).
  GitLab CI is a best-effort mirror (GitHub is authoritative).
- **Releases**: pushing `v*` publishes framework-dependent bundles
  (`linux-x64`, `linux-arm64`, `win-x64`) with version stamped from the tag,
  `SHA256SUMS.txt`, per-bundle SPDX SBOMs, and Sigstore build-provenance
  attestation. Rollback = redeploy the previous folder; schema changes are
  additive, so older binaries keep working (see `docs/OPERATIONS.md`).
- **Deploy**: systemd timer+service (hardened unit), Windows scheduled task
  (`deployment/windows/Install-SPO2SQLTask.ps1`), or Docker
  (`docker build -t spo2sql:local .` — defaults to `--validate-only`).

---

## Security

- No credentials, certificates or connection strings in source control
  (ignore rules cover `*.pfx`, `*.env`, `secrets.json`); secrets via env/user
  secrets/DPAPI, rotatable without redeploying.
- HTTPS-only SharePoint URLs; SQL encryption enforced by default; Entra
  passwordless SQL auth supported. XML parsing prohibits DTDs/external
  resolvers; all SQL identifiers are bracket-escaped and values parameterized.
- Release artifacts are checksummed, SBOM'd and attested; workflows run with
  least-privilege tokens and SHA-pinned actions.

See [`docs/SECURITY.md`](docs/SECURITY.md) for the full guide.

---

## Known limitations

- **Incremental deletions** are only reconciled by full syncs
  (`Application:DailyMode=false`). The evaluated Microsoft Graph delta path
  was not adopted — decision record in `docs/GRAPH-SPIKE.md`.
- **Legacy tables** keep their non-unique `SourceItemId` index until migrated
  with `deployment/sql/unique-sourceitemid-index.sql` (destructive dedupe —
  back up first).
- **Retention is opt-in**: with `Sql:SoftDeleteRetentionDays=0` (default),
  soft-deleted rows and `SyncRuns` history are kept indefinitely.
- **Long transactions**: the apply transaction spans the SharePoint read;
  extremely large lists hold staging locks for the read duration (bounded by
  design, see `docs/PERFORMANCE.md`).
- **Live tenant coverage**: CSOM behaviour against a real tenant is covered
  by the opt-in live suite, not by PR CI (secrets are never exposed to forks).

---

## Contributing

See [`CONTRIBUTING.md`](CONTRIBUTING.md) for setup, standards and the PR
checklist. Branch, don't commit to `master`; keep the local loop green
(build `-warnaserror`, unit tests with the filter above, `dotnet format`
verify) and document anything you could not verify (especially live
SharePoint behaviour).

## License

MIT.
