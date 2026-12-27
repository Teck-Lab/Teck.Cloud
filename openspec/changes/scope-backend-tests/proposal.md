## Why

PR #151 changed only preview tooling and documentation, yet ran the backend matrix.

## What Changes

Scope backend suites to verified project owners and Nx consumers. Retain the full inventory when the impact is uncertain. Keep tooling tests and required gates.

## Capabilities

### New Capabilities

- `ci/affected-checks` covers project selection and safe fallback.

## Impact

Teck.Cloud verification workflows and tooling only. No runtime, credential or branch protection changes.
