## Summary

<!-- What does this change do, and why? Link the related issue: Fixes #123 -->

## Changes

-

## Verification

<!-- Paste the commands you ran and their outcomes. Be specific. -->

- [ ] `dotnet build SPO2SQL.sln -warnaserror` — clean
- [ ] Unit suites pass: `dotnet test SPO2SQL.sln --filter "FullyQualifiedName!~IntegrationTests&FullyQualifiedName!~LiveTests"`
- [ ] `dotnet format SPO2SQL.sln --verify-no-changes` — clean
- [ ] SQL integration tests run against a real SQL Server (if SQL code changed):
      `SPO2SQL_TEST_SQL_CONNECTION=... dotnet test tests/SPO2SQL.IntegrationTests`
- [ ] Live SharePoint behaviour checked (if SharePoint/CSOM code changed), or
      explicitly noted as not verified against a tenant

## Risk / rollout notes

<!-- Anything reviewers or operators should know: schema changes, config
     changes, canary steps, rollback considerations. -->
