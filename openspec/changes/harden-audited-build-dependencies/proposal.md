# Harden audited build dependencies

## Why

The audited NuGet fix, Bun audit repair, and Keycloak image remediation are composed on the maintenance PR to main. The required history scan on that candidate reports previously verified historical false positives. Resolve only those exact historical cases while retaining every gate.

## What Changes

- Retain Microsoft.Bcl.Cryptography 10.0.16 and the native .NET locks on the maintenance branch. Verify normal and static profiles there and independently replay all four restore profiles on the pinned commerce source.
- Retain the frozen Bun lock and minimatch 11.0.10 override for GHSA-3924-r96c-gp9w. Verify the actual final audit step.
- Retain the already-published Keycloak image inputs and verify the completed composed-image proof and the final affected-image gate. No new diagnosis or image input change.
- Add exact historical false-positive entries for documented OpenAPI checksums and test-only fixture cases. Keep full-history scanning, fetched refs, detector rules and failure behavior unchanged.

## Capabilities

### New Capabilities

None. The NuGet lock refresh, Bun dependency audit repair, and Keycloak image input remediation are non-behavioral deliverables. The history-scan ledger correction is also a non-behavioral deliverable.

### Modified Capabilities

None. A change to an identity or product contract requires separate planning. `skip_specs: true` declares that this change has no behavior deltas.

## Impact

Central .NET package metadata and generated locks; root Bun override and generated lock; digest-pinned Keycloak Dockerfile/runtime descriptor; exact historical false-positive ledger. No schema migration, deployment, or change to public routes or tenant/authorization semantics.
