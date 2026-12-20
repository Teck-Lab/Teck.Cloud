## Why

Reconcile Commerce integration with the landed main dependency, history-scan and CI fixes without changing purchase behavior.

## What Changes

Refresh the landed Commerce implementation and Lefthook controls on a fresh integration branch from verified `main`. Deliver one managed sync PR through the existing child, TECCL-63, then collect fresh native CI and both-tier acceptance on the refreshed parent draft. Retain the landed history ledger and scan scope; no new exemption, scanner change, history rewrite, receipt infrastructure or workflow.

## Capabilities

No application or spec-level capability change. The reviewed sync child replaces the direct App file uploads. The managed child push, exact-head review and GitHub App squash are separate from the parent draft and its A1-A5 acceptance. No new product issue, tool, permission or fixture is in scope.

## Impact

Teck.Cloud only. Begin with the landed backend #42, web #29 and fixture #93. Keep draft #39 and both older integration refs untouched. Teck Lab Coordination owns the refreshed integration and parent candidate, Columbo (Local) is the sole sync writer, and Lovelace owns existing assembled acceptance. Preserve the security, coverage and purchase requirements; final merge and deployment are on hold.
