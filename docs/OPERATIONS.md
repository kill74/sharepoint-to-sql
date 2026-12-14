# SPO2SQL Operations Runbook

SPO2SQL is a run-to-completion scheduled job: it syncs SharePoint lists to SQL
Server, then exits. It is **not** a long-running service — schedule it
(hourly/daily) per environment and alert on its exit code and checkpoint
freshness.

## Exit codes

| Code | Meaning | Operator action |
| --- | --- | --- |
| 0 | Success (all lists synced) | None |
| 1 | Generic failure or cancellation | Check logs for the failing list/phase |
| 2 | Configuration invalid (options, legacy XML, SQL encryption policy) | Fix configuration; run `--validate-only` |
| 3 | Startup health checks or list-access validation failed | Fix connectivity/credentials/permissions |
| 4 | Partial failure: some lists failed, the rest committed | Fix the named list(s) and re-run; successful lists are already committed |
| 5 | Already running: another invocation holds a list lock | Nothing to fix; two schedules overlapped. Align the schedule if this repeats |

## Pre-flight validation

Before first scheduled run (and after any configuration change):

```bash
SPO2SQL_Sql__ConnectionString='...' ./SPO2SQL.Console --validate-only
```

`--validate-only` validates options (including certificate loadability and
expiry), parses the legacy XML and requires at least one active list, runs the
SharePoint/SQL health checks, and verifies access to every configured list —
without writing any data. Exit codes above apply. It does **not** prove
you hold DDL/schema rights on the SQL database, that mapped-field types match
existing column types, or that the app identity can read item *data* (list
access only) — first-run schema creation happens on the first real sync.

## Deployment

Prerequisite: .NET 10 runtime on the host (framework-dependent publish), or
publish self-contained.

### Linux (systemd)

```bash
groupadd --system spo2sql && useradd --system --gid spo2sql --home-dir /opt/spo2sql spo2sql
dotnet publish src/SPO2SQL.Console/SPO2SQL.Console.csproj -c Release \
  -r linux-x64 --self-contained false -o /opt/spo2sql
chown -R spo2sql:spo2sql /opt/spo2sql
mkdir -p /etc/spo2sql && chown spo2sql:spo2sql /etc/spo2sql
cp deployment/environment.example /etc/spo2sql/spo2sql.env   # fill in, chmod 600
mkdir -p /opt/spo2sql/XmlConfig && cp /path/to/UserConfig.xml /opt/spo2sql/XmlConfig/
# (a ready-to-edit template ships in the publish folder: XmlConfig/UserConfig.sample.xml)
cp deployment/spo2sql.service deployment/spo2sql.timer /etc/systemd/system/
systemctl daemon-reload && systemctl enable --now spo2sql.timer
journalctl -u spo2sql.service -f
```

The service unit has `Restart=no` on purpose: a failed run must page a human,
not loop. The timer (`OnCalendar=daily`, adjust as needed) triggers runs.

### Windows (Task Scheduler)

1. Publish `-r win-x64` to a folder writable only by the service account.
2. Store secrets as machine/user environment variables with the `SPO2SQL_` prefix (see `deployment/environment.example`), or run `--setup-secrets` once as the service user to populate the DPAPI store.
3. Create a scheduled task: trigger daily (or hourly), action `SPO2SQL.Console.exe`, start-in = publish folder, run whether logged on or not (supply the service account's password in the task properties), stop task after 1 hour if still running.
4. Set the task to **not** restart on failure more than once — alert on exit codes instead.
   Or automate steps 3–4 with `deployment/windows/Install-SPO2SQLTask.ps1 -PublishDir <folder> -At 02:00 -UserName 'CONTOSO\spo2sql-svc' -Credential (Get-Credential)`.

### Docker

```bash
docker build -t spo2sql:local .
docker run --rm --env-file /etc/spo2sql/spo2sql.env \
  -v /opt/spo2sql/XmlConfig:/app/XmlConfig:ro spo2sql:local --validate-only
docker run --rm --env-file /etc/spo2sql/spo2sql.env \
  -v /opt/spo2sql/XmlConfig:/app/XmlConfig:ro spo2sql:local --Application:ValidateOnly=false
```

The image runs as the non-root `spo2sql` user and defaults to
`--validate-only`. Schedule it from cron, Kubernetes CronJob, or your cloud
scheduler exactly like the systemd/Task Scheduler variants.

## Monitoring

### Checkpoint freshness (primary alert)

Every successful list advances `Metadata.LastRefreshDate`. Alert when any
expected table is older than your sync window (e.g. 2× schedule interval):

```sql
SELECT TableName, LastRefreshDate,
       DATEDIFF(HOUR, LastRefreshDate, SYSUTCDATETIME()) AS AgeHours
FROM Metadata
ORDER BY LastRefreshDate;
```

### Recent failures

`SyncRuns` holds one history row per list per run (status, counts, duration,
error):

```sql
SELECT TOP 50 StartedUtc, TableName, Mode, Status, ItemsRead,
       ItemsUpdated, ItemsInserted, SoftDeleted, DurationMs, Error
FROM SyncRuns
ORDER BY StartedUtc DESC;
```

Suggested alerts: any `Failed` row in the last run window (exit code 4), no
`Completed` row for a table inside its expected window, p95 `DurationMs`
trending up, repeated health-check failures (exit code 3).

Metrics/traces: set `OTEL_EXPORTER_OTLP_ENDPOINT` to ship to your collector.
Console telemetry export is development-only (`Application:EnableConsoleTelemetry`).
The `spo2sql.checkpoint.age` gauge and `spo2sql.lists.failed` counter feed the
sample alert rules in `deployment/alerts/prometheus-rules.yaml`; the SQL above
is also collected in `deployment/sql/monitoring-queries.sql`.
For push-style alerting, set `Application:AlertWebhookUrl` (or
`SPO2SQL_Application__AlertWebhookUrl`): any non-zero outcome POSTs a small
generic JSON payload `{app, exitCode, message, timestampUtc}` (message
truncated to 2000 chars, ISO-8601 `O` timestamp, `application/json;
charset=utf-8`) — adapt it in your integration endpoint for Teams/Slack/
PagerDuty native shapes. Fires for run failures (exits 1–5) and pre-host
configuration failures (exit 2); the interactive `--setup-secrets` helper
never alerts. Delivery is best-effort with a 10s timeout, no redirects, and
never changes the exit code.

## Canary procedure for new builds

1. Run `--validate-only` on the target host.
2. Sync a single low-risk list with `./SPO2SQL.Console --list=<ListName>` (or `--list <SharepointPath>`), then compare `SyncRuns` counts and spot-check rows in SQL against SharePoint.
3. Check logs for throttling retries; adjust `MaxParallelLists` / `SharePointPageSize` if needed.
4. Roll out to the full list set.

## Backup and rollback

- **Application**: keep the previous publish folder; rollback = point the schedule at it. Schema changes are additive only (new columns/indexes), so an older binary works against a newer schema.
- **Database**: destination tables are restored content; back them up on your normal SQL schedule.
- **Retention is irreversible**: when `Sql:SoftDeleteRetentionDays > 0`, expired soft-deleted rows *and* `SyncRuns` history older than the window are hard-deleted. That same setting therefore also bounds history (`0` = keep forever). Back up before enabling it.
- **Unique-index migration** (`deployment/sql/unique-sourceitemid-index.sql`) is destructive by design (it de-duplicates rows): take a backup first, test on a restored copy, and note that rolling back means restoring that backup.

## Configuration reference

See `docs/Configuration/README.md` for the full option list; the classes
`ApplicationOptions`/`SqlOptions`/`SharePointOptions` in
`src/SPO2SQL.Console/Configuration/` are the source of truth. Notable
production settings: `Application:DailyMode` (incremental vs full),
`Application:AllowLegacyAuthentication` (default false; legacy opt-in),
`Application:AlertWebhookUrl` (failure notifications),
`Sql:UseAzureIdentity` (passwordless Entra SQL auth),
`Sql:ApplyCommandTimeoutSeconds`, `Sql:AllowEmptyFullSync`,
`Application:ShutdownTimeoutSeconds` (keep systemd `TimeoutStopSec` above it),
`Application:JsonConsoleLogging` (structured logs for shippers),
`Sql:SoftDeleteRetentionDays` (0 = keep soft-deleted rows forever),
`Sql:SharePointPageSize` / `Sql:SqlBulkCopyBatchSize` (tune independently).

## Incident playbooks

- **Exit 3 (health checks)**: connectivity/credentials/permissions. Confirm
  `SPO2SQL_SharePoint__*` and SQL encryption settings, check the cert is
  loadable and unexpired, then `--validate-only` for the detailed error.
- **Exit 4 (partial failure)**: the log and `SyncRuns` name the failing
  list(s); successful lists already committed. Fix that list (mapping,
  permissions, type drift from the error text) and re-run — replays are
  idempotent. A repeated failure on the same list with a truncation or
  conversion message usually means a SharePoint field changed type: check
  the XML `datatype` or reset that destination table from backup.
- **Exit 5 (already running)**: another invocation holds a list lock —
  usually overlapping schedules. Nothing is wrong with the held run; align
  the schedules if it repeats. Mixed runs (some lists synced, some held)
  exit 0 with a warning and a summary count, and increment
  `spo2sql.lists.lockheld`.
- **Certificate expiry**: startup rejects expired certs (exit 2) and warns
  within 30 days. Rotate per `docs/SECURITY.md` (add new credential to the
  app registration first, deploy the new PFX, then remove the old one).
- **SharePoint throttling (429s in logs)**: lower
  `Application:MaxParallelLists` and/or `Sql:SharePointPageSize`, keep
  retries enabled (Retry-After is honoured).
- **SQL down mid-run**: in-flight lists roll back (checkpoint unchanged) and
  the run exits 4 (or 1 if it never got started); history recording is
  best-effort and may be missing for that window — the exit code and logs
  are the source of truth until SQL returns.

## Credential rotation

Environment-backed secrets rotate by updating the variables and restarting
the schedule (no redeploy). App-only certificates: watch for the startup
warning when expiry is within 30 days; validation rejects expired or
unloadable certificates. See `docs/SECURITY.md` for the full procedure.
