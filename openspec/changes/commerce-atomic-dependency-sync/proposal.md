## Why

Reconcile Commerce integration with the landed main dependency, history-scan and CI fixes without changing purchase behavior.

## What Changes

Refresh the landed Commerce implementation and Lefthook controls on one new release head based on verified `main`. Open one draft into `main` for TECCL-10 and collect its native CI and both-tier acceptance. TECCL-63 records preparation and publication evidence, not a separate PR. Retain the landed history ledger and scan scope; no new exemption, scanner change, history rewrite, receipt infrastructure or workflow.

Draft #105 already received its one authorized update. The completed payment-fence and basket-conflict proofs stand. This amendment changes only how Columbo measures full coverage locally: use the existing direct runner to compare the clean candidate with the unchanged baseline, without generating a publication receipt or allowing a baseline write. No product, test, PR or release changes are authorized.

## Capabilities

No application or spec-level capability change. The main-based draft replaces the rejected fresh-integration route. Use GitHub App publication only; never push the release head with managed Git or change branch protections. No new product issue, tool, permission or fixture is in scope.

## Impact

Teck.Cloud only. Begin with the landed backend #42, web #29 and fixture #93. Keep draft #39 and both older integration refs untouched. Teck Lab Coordination owns the parent draft and publication, Columbo (Local) is the sole candidate preparer and designated App publisher on v28, and Lovelace owns existing assembled acceptance. Preserve the security, coverage and purchase requirements; final merge and deployment are on hold.
