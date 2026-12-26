# Proposal

## Why

The required SharedKernel integration job linked from [Teck.Cloud #139](https://github.com/Teck-Lab/Teck.Cloud/issues/139) timed out after WebAuthn credential removal without reporting what the browser reached. The harness gap is confirmed; the timeout cause is not. A passing isolated run does not explain the failure or clear required CI.

## What Changes

- Route native-error browser failures through sanitized diagnostics that distinguish an observed safe page classification from unavailable evidence and a timed-out wait (criterion 1).
- Keep the native error predicate, no-callback assertion and 20-second wait budget. Honor linked caller and runner cancellation without reporting it as a browser failure. Prove a controlled failure and the existing credential-removal flow (criterion 2).
- Treat a reproducible timeout cause as a separate finding from the confirmed harness defect. Require ordinary CI and exact-head review for this repair. If infrastructure is implicated, require attributable evidence and an authorized route to fresh required CI before clearing the dependent work (criterion 3).

## Capabilities

### New Capabilities

- `identity-browser-diagnostics`: Safe failure evidence for native Keycloak error assertions in the SharedKernel browser fixture.

### Modified Capabilities

None. No product authorization, sign-in or credential behavior changes.

## Impact

One standalone Teck.Cloud Maintenance PR, owned by the Product delivery implementation owner after Plan Review. No child issues, shared API agreement, migrations, deployment or new CI infrastructure. Keep the Worker Capacity PR #88 and its holds unchanged. No timeout tuning, test weakening, raw browser output or unchanged reruns.
