## Why

Reconcile Commerce integration with the landed main dependency, history-scan and CI fixes without changing purchase behavior.

## What Changes

Deliver one verified dependency and CI sync if needed, a one post-sync configuration and history-ledger order reconciliation on the two scoped paths, and fresh native CI on the assembled draft. The ledger retains the exact landed entry and comment sets; no new exemption, scanner change, or history rewrite. Treat historic candidates as evidence, not delivery artifacts. Add no CI receipt or new workflow.

## Capabilities

No application or spec-level capability change. The final publication amendment replaces the in-place #39 recovery with a normal branch from live `main` and one replacement draft PR through the existing GitHub App tools. Retain the old branch and PR as history, carry exactly the reviewed composed tree, and keep every release gate. No new tool, permission, fixture or child is in scope.

## Impact

Route Storefront and Admin PR #29 to `integration/teccl-10-commerce` alongside backend PR #42. Verify both landings there before Stage 3. Draft #39 is the historical integration PR; after the reviewed cutover, its replacement is the sole open Commerce integration PR into `main`. Preserve the existing security, coverage, web maintenance and purchase requirements.
