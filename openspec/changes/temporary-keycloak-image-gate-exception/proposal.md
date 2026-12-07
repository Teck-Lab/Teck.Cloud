## Why

The required image-scan lane rejects the current pinned upstream Keycloak image for three known fixable package findings. Permit a narrowly scoped, time-limited acceptance only if independently captured scanner evidence proves the gate has accounted for every fixable finding on the actual built image.

## What Changes

- Retain the native blocking scan while capturing a baseline evidence pair.
- Thereafter verify the full and fixable report pair for identity and completeness before evaluating the temporary exception. Keep both raw reports and a separate decision artifact; missing or inconsistent evidence fails the image gate.
- Limit acceptance to the reviewed Keycloak base and exact findings before the UTC cutoff. Keep every other finding subject to the existing policy; do not change the image or publish it.

## Capabilities

### New Capabilities

- `keycloak-image-vulnerability-gate`: Verifiable report collection and bounded risk acceptance for the affected Keycloak candidate.

### Modified Capabilities

None.

## Impact

Changes only the affected container validation path and its tooling tests. No runtime, public contract, deployment, data migration, or tenant authorization change. Proof is the no-waiver hosted capture, deterministic fixture tests, and exact-candidate hosted evidence.
