## Why

Reconcile Commerce integration with the landed main dependency, history-scan and CI fixes without changing purchase behavior.

## What Changes

Deliver one verified dependency and CI sync if needed, a one post-sync configuration and history-ledger order reconciliation on the two scoped paths, and fresh native CI on the assembled draft. The ledger retains the exact landed entry and comment sets; no new exemption, scanner change, or history rewrite. Treat historic candidates as evidence, not delivery artifacts. Add no CI receipt or new workflow.

## Capabilities

No application or spec-level capability change.

## Impact

Route Storefront and Admin PR #29 to `integration/teccl-10-commerce` alongside backend PR #42. Verify both landings there before Stage 3. PR #39 is the sole Commerce integration PR into `main`. Preserve the existing security, coverage, web maintenance and purchase requirements.
