## Why

Reconcile Commerce integration with the landed main dependency, history-scan and CI fixes without changing purchase behavior.

## What Changes

Refresh the landed Commerce implementation and Lefthook controls on one new release head based on verified `main`. Open one draft into `main` for TECCL-10 and collect its native CI and both-tier acceptance. TECCL-63 records preparation and publication evidence, not a separate PR. Retain the landed history ledger and scan scope; no new exemption, scanner change, history rewrite, receipt infrastructure or workflow.

The initial release draft now exists as #105. The current amendment authorizes planning one update of that same draft head from its pinned predecessor to the reviewed three-file correction. The initial creation steps are historical. The update requires independent Plan Review and separate Coordination publication authorization; it is not a new branch, PR, or merge authorization.

## Capabilities

No application or spec-level capability change. The main-based draft replaces the rejected fresh-integration route. Use GitHub App publication only; never push the release head with managed Git or change branch protections. No new product issue, tool, permission or fixture is in scope.

## Impact

Teck.Cloud only. Begin with the landed backend #42, web #29 and fixture #93. Keep draft #39 and both older integration refs untouched. Teck Lab Coordination owns the parent draft and publication, Columbo (Local) is the sole candidate preparer and designated App publisher on v28, and Lovelace owns existing assembled acceptance. Preserve the security, coverage and purchase requirements; final merge and deployment are on hold.
