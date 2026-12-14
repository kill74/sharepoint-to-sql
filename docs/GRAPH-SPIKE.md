# Microsoft Graph evaluation — decision record

**Status: evaluated, not adopted. The prototype was removed from the codebase
in the production-readiness hardening pass (v2.2.0).** CSOM remains the
production read path. This page is kept as the record of what was learned and
what would have to be true to revisit the decision.

## What the spike did (historical)

`GraphListReader` (formerly under `SPO2SQL.Core/SharePoint/Graph/`) resolved
site → list by display name and streamed pages as `ISyncItem`s with the same
shape `SPOList.ReadPagesAsync` produces, reusing the staging/bulk-copy/apply
machinery. Delta mode used `/items/delta` with a `@microsoft.graph.deltaLink`
token and honoured `Retry-After` on 429/503/408/504. It was covered by
fake-HTTP unit tests and never wired into the sync pipeline.

## Why it was not adopted

1. **No measured win.** The adoption bar was ≥30% faster reads on a live
   tenant benchmark; that benchmark was never run because the remaining
   blockers below were unresolved and CSOM read time stops dominating once
   `ViewFields` projection + page streaming landed.
2. **User fields are a schema break.** CSOM `User` fields become integer
   `LookupId` in `[int]` columns. Graph identifies users by GUID/UPN/email,
   which does not fit those columns without a new-table schema divergence or
   per-user lookups.
3. **Unresolved design work.** Delta-token persistence per table, delta
   deletion handling inside incremental runs, integer-`Id` projection
   verification, and a re-tuned throttling profile were all designed on
   paper but none were implemented or reviewed for production.

## Revisit criteria

Reopen only with all of: a live-tenant benchmark showing ≥30% faster reads on
representative lists, an approved answer for the User-field schema decision,
and a design for transactional `DeltaLink` persistence + delta deletions.
