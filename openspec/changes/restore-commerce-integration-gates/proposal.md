# Restore Commerce integration coverage and security checks

## Why

On Commerce integration, the expired checkout binding replay misses the existing Orders coverage floor, and the locked `semver` resolution fails the existing dependency audit. Applying either correction alone leaves a gate failing; land the two corrections together in one integration PR.

## What Changes

- **A. Regression coverage:** Test the existing expired checkout replay and make customer and admin order-list continuation coverage deterministic. Commit only ratchet-required upward baseline adjustments.
- **B. Dependency sync:** Carry the exact, already-landed `package.json` and `bun.lock` fix from main into Commerce integration, without unrelated resolution changes.
- **C. Delivery:** Verify both gates on one candidate and record the integration landing SHA and evidence. Keep the existing Commerce PR #77 and its reconciliation outside this change.

## Capabilities

No new or modified behavior requirements. This change verifies existing Orders behavior and synchronizes build tooling; there is no spec delta.

## Impact

Teck.Cloud Orders aggregate tests, the coverage baseline only where required, and the two root Bun input files. No production, contract, migration, CI policy, branch policy, or deployment changes. One implementation owner and one integration PR; no sub-issues or separate PR to main.
