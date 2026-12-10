## Why

The upstream Keycloak 26.8.2-4 rebuild contains the `sqlite-libs` release that fixes three findings blocking the themed image. The current failed scan reports an exit code without showing the package and versions needed to fix it. Ship the upstream fix and explain future failures without changing enforcement.

## What Changes

- Pin the same immutable Keycloak rebuild in both Dockerfile stages and the runtime descriptor.
- Keep the native Trivy gate with no suppressions. Add an Actions summary that identifies the image and step, shows blocking package findings, and distinguishes scanner or report errors from findings.
- Keep both raw Trivy JSON reports and native SARIF on the runner only. Upload complete allowlisted vulnerability rows, the verified scan outcome and provenance, and a safe summary; never upload secret-bearing scanner payloads.

## Capabilities

### New Capabilities

- `keycloak-image-vulnerability-gate`: Digest-bound remediation, unchanged native enforcement and actionable scan evidence. The change directory retains its historical name; this proposal supersedes the earlier risk exception.

### Modified Capabilities

None.

## Impact

The themed Keycloak image and its Actions validation lane change. Public contracts, identity configuration, data migrations and deployment do not. Keep the original failed diagnostics run as historical evidence; verify the rebuilt image, native gate and identity runtime on the new exact backend and integrated candidates without replaying the old pin.
