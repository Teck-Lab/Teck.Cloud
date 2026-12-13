## Why

Required CI stops on three historical false positives and on Maven Central throttling during the Keycloak build.

## What Changes

Correct the exact ignore entries and retry throttled downloads on a fixed Central mirror. Keep existing CI jobs and test the repair through them.

## Capabilities

### New Capabilities

- `ci/required-verification` covers history scanning and identity image builds.

## Impact

Teck.Cloud CI and the Keycloak image builder. No deployment or branch rule changes.
