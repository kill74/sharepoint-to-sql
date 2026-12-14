# Implementation Status

## Current state

The rewrite is complete (.NET 10); the legacy .NET Framework snapshot was
removed from the repository after the production-readiness hardening pass.

| Area | Status |
| --- | --- |
| Host, dependency injection, options validation | Done |
| Structured logging bridged from the Core library | Done |
| SharePoint paging and cancellation | Done |
| Per-list transaction (data + checkpoint commit together) | Done |
| UTC watermark for incremental syncs | Done |
| Unified `SyncSettings` passed to the sync layer | Done |
| App-only authentication with certificate | Done |
| Real SharePoint/SQL startup health checks | Done |
| `--setup-secrets` in the real console host | Done |
| End-to-end async (CSOM, ADO.NET, retries) | Done |
| Bulk SQL writes and bounded parallel list processing | Done |
| OpenTelemetry metrics (`SPO2SQL` meter, console/OTLP exporter) | Done |
| Nullable reference types enforced without blanket suppressions | Done |
| CI on Linux and Windows with format and NuGet audit | Done |

## Validation

```bash
dotnet restore SPO2SQL.sln
dotnet build SPO2SQL.sln --no-restore -warnaserror
dotnet test SPO2SQL.sln --no-build --no-restore --filter "FullyQualifiedName!~IntegrationTests&FullyQualifiedName!~LiveTests"
dotnet format SPO2SQL.sln --verify-no-changes --no-restore
```

The build is warning-free; the unit test suite covers CAML generation, retry
behaviour (sync and async), configuration binding/validation, XML list mappings,
logging routing, and exit-code propagation. (The sync `RetryPolicy` overloads
were removed; only the async pipeline remains.)

## Remaining work

- Nothing outstanding from the original modernization plan. SQL integration
  tests run in CI against a containerized SQL Server; live SharePoint smoke
  tests (`tests/SPO2SQL.LiveTests`) run weekly when a test tenant's secrets
  are configured.
