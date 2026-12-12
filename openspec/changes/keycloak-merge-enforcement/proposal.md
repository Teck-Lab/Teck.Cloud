# Proposal

## Why

An editable PR workflow can report CI success, but cannot independently authorize its own inherited Keycloak vulnerability exception. Require a protected and current merge decision without weakening existing checks.

## What Changes

- Require a protected, pinned verifier, exact-build authenticated evidence and fail-closed merge admission for inherited Keycloak exceptions.
- Prove permitted, denied and recovered merges in a separately authorized non-production target. The product consumer remains a separate conditional integration. No live production exception, protected settings change, application migration or deployment is authorized by this change.

## Capabilities

### New Capabilities

- `keycloak-exception-merge-authority`: Independent merge admission (A2) and exact attested package/image evidence (A3).

### Modified Capabilities

None.

## Impact

Protected verifier, read-only verdict consumer and authorized merge admission share a versioned contract. Existing CI and security checks retain their requirements. A separately authorized protected target and test authority are prerequisites for runtime proof; unavailable capability leaves the native gate in force.
