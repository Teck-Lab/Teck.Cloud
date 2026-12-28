## Why

PR #151 changed only preview tooling and documentation, yet ran the backend matrix.

## What Changes

Scope backend suites to verified project owners and Nx consumers. Use declared inputs for contracts and tooling. Fail planning on missing test targets. Keep required gates.

## Capabilities

### New Capabilities

- `ci/affected-checks` covers project selection and graph validation.

## Impact

Teck.Cloud verification workflows and tooling only. No runtime, credential or branch protection changes.
