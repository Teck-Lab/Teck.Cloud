## Design

Resolve affected targets before provisioning test runners. A PR into an integration branch can reuse validated reports and run sandbox KIND for platform changes. PRs into main and main pushes require fresh .NET measurement for relevant changes and both modes for cluster changes. Unknown targets default to the stricter path. Retain the identity browser test for shared web changes.

The gate accepts only planned skips. Missing scope, failed selection or failed jobs block publication. Cached reports must match the checkout fingerprint. Main can seed a cache but never consumes it. Reverting the workflow and selection tooling restores the previous full runs.

## Verification plan

Test lane selection and rejection of invalid results with node:test. Run Nx against representative paths, Bun component coverage, Actionlint and Zizmor. On GitHub verify the PR merge candidate via Affected checks and Security and quality gate. Cross-run reuse requires a successful seed and an eligible subsequent PR.
