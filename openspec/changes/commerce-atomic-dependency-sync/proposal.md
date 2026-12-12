## Why

The prior sync and its failed required jobs establish why to use one PR: the baseline's audited .NET restore fails before the Bun audit; fixing NuGet alone leaves `minimatch` 11.0.8 and the old Keycloak digest; fixing Bun and Keycloak alone would leave the failing `NU1903` restore. Neither is independently green with the unchanged gates. Do not split the atomic dependency sync into red intermediate PRs or bypass checks.

## What Changes

Carry only the already-landed .NET, Bun and Keycloak input repairs into the separate Commerce integration branch. Keep branch and scanner policy unchanged. Require pre-squash prediction and exact post-squash PR #39 verification before downstream work can resume.

Deliver one independently green 15-file dependency sync to Commerce integration, then copy only the exact current-main OpenSpec config on a separate independently green PR from the verified landed sync. Keep the final parent integration and downstream work gated on the fresh hosted merge checkout after the second squash. The historical ledger landing is not accepted by this change.

## Capabilities

No new or modified application capabilities; dependency inputs and verification only.

## Impact

Repository dependency manifests/locks and the two Keycloak source pins; only `openspec/config.yaml` in the separate follow-up. No change to product contracts, tenant behavior, deployment, migrations, runner behavior or existing PR settings.
