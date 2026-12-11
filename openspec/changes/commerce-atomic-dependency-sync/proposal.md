## Why

The prior sync and its failed required jobs establish why to use one PR: the baseline's audited .NET restore fails before the Bun audit; fixing NuGet alone leaves `minimatch` 11.0.8 and the old Keycloak digest; fixing Bun and Keycloak alone would leave the failing `NU1903` restore. Neither is independently green with the unchanged gates. Do not split the atomic dependency sync into red intermediate PRs or bypass checks.

## What Changes

Carry only the already-landed .NET, Bun and Keycloak input repairs into the separate Commerce integration branch. Keep branch and scanner policy unchanged. Require pre-squash prediction and exact post-squash PR #39 verification before downstream work can resume.

Land a separately verified, order-only reconciliation on already-patched main before starting the atomic sync. It must preserve every existing history-scan entry and the scanner policy. No reconciliation file enters the atomic payload.

## Capabilities

No new or modified application capabilities; dependency inputs and verification only.

## Impact

Repository dependency manifests/locks and the two Keycloak source pins. No change to product contracts, tenant behavior, deployment, migrations, runner behavior or existing PR settings.
