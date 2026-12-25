# Contributing to SPO2SQL

Thanks for your interest in contributing. This guide covers local setup, the
quality bar CI enforces, and how changes land.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (version pinned by `global.json`)
- Network access to a SharePoint Online site and a SQL Server instance if you
  want to run end-to-end or integration tests (unit tests need neither)

## Build, test, format

```bash
dotnet restore SPO2SQL.sln
dotnet build SPO2SQL.sln --no-restore -warnaserror
dotnet test SPO2SQL.sln --no-build --no-restore --filter "FullyQualifiedName!~IntegrationTests&FullyQualifiedName!~LiveTests"
dotnet format SPO2SQL.sln --verify-no-changes --no-restore
```

All four must be green. Warnings are treated as errors and nullable reference
types are enforced — please fix warnings instead of suppressing them broadly.

### SQL integration tests (opt-in)

The integration suite needs a real SQL Server (a container is enough); without
the connection variable the tests fail loudly instead of passing silently:

```bash
docker run -d --name spo2sql-sql -e ACCEPT_EULA=Y \
  -e MSSQL_SA_PASSWORD='YourStrong!Passw0rd' -p 1433:1433 \
  mcr.microsoft.com/mssql/server:2022-latest@sha256:aa8b3d8c1fcfbc2613c30c9f47df4cdb83cca7d1af3793809be23d9268dc8aff

export SPO2SQL_TEST_SQL_CONNECTION="Server=localhost,1433;Database=master;User Id=sa;Password=YourStrong!Passw0rd;TrustServerCertificate=true"
dotnet test tests/SPO2SQL.IntegrationTests
```

Any change to `SPO2SQL.Core/SqlServer` must pass this suite. Changes to
SharePoint/CSOM code should ideally be exercised against a real tenant; if
you cannot, say so explicitly in the PR (the template has a checkbox).

## Ground rules

- **Branch, don't commit to `master`.** Use descriptive branches
  (`fix/...`, `feat/...`, `perf/...`); `master` changes through reviewed PRs.
- **Async and cancellation everywhere.** New I/O must accept a
  `CancellationToken` and use `ConfigureAwait(false)` in the core library.
- **No secrets in source control.** Configuration examples keep placeholder
  values; real credentials belong in user secrets / environment variables.
- **Keep diffs focused.** Smallest correct change; match existing naming,
  logging (`Logger` bridge in Core, `ILogger` in Console), and error handling.
- **Tests with changes.** Bug fixes need a regression test; behaviour changes
  need unit tests (and integration tests where SQL is involved).
- **Docs move with code.** Update `README.md`, the relevant `docs/` page, and
  `CHANGELOG.md` ([Unreleased]) when behaviour, configuration, or operations
  change.

### Updating dependencies

Package versions are centralised in `Directory.Packages.props` (CPM) and every
project commits a `packages.lock.json`; CI restores with `--locked-mode`, which
requires **all** lock files to agree with the CPM versions.

Dependabot only rewrites the lock files of projects that *directly* declare a
bumped package, so a NuGet version bump usually leaves the other lock files
stale and CI fails with `NU1004` ("lock file is inconsistent with the project
dependencies"). Before merging any Dependabot NuGet PR (or any manual CPM
version change), regenerate the full lock set and commit it together with the
version bump:

```bash
dotnet restore --force-evaluate   # rewrites every packages.lock.json
git add Directory.Packages.props '**/packages.lock.json'
```

Do not merge a red Dependabot NuGet PR by admin override, and do not delete the
lock files to make CI pass — they are the supply-chain control that pins exact
package versions and content hashes.

## Pull requests

Fill in the PR template honestly — commands run, suites passed, and anything
not verified (especially live SharePoint behaviour). CI runs build, format,
unit tests with a coverage ratchet, SQL integration tests, NuGet audit, and
CodeQL on every PR.

## Reporting security issues

Do **not** open a public issue for vulnerabilities or exposed credentials.
Contact the maintainer privately (see `docs/SECURITY.md`) so fixes can ship
before disclosure details spread.
