# Proposal

## Why

Full-history secret scanning is failing on `main`, and repeated Maven Central throttling can stop the Keycloak theme image build before Kubernetes E2E starts. Both required checks must work on one repair candidate and on the landed `main` revision, independently of the Keycloak scan-removal PR.

## What Changes

- Restore the existing full-history scan and remove malformed ignore input. Resolve exact findings before accepting a clean result, and retain proof that a synthetic finding still fails the scan.
- Recover the pinned Keycloak theme image build from repeated HTTP 429 responses using a bounded Maven Central mirror fallback. Keep integrity checks and prove the image was built and tested in full KIND mode.
- Keep signing, branch protection, CodeQL, required check identities and unrelated image scanning unchanged.

## Capabilities

### New Capabilities

- `ci/required-verification`: The full-history scanning and throttling-resilient identity image verification contracts (acceptance criteria 1 and 2). Acceptance criterion 3 is protected CI evidence on the candidate and the landing SHA, not a new check.

### Modified Capabilities

None.

## Impact

Teck.Cloud CI and identity image build inputs only. The repository security owner handles any real exposures privately; the CI/identity build owner handles source and verification. No service API, identity or tenant contract, data migration, runtime deployment, or artifact publication changes.
