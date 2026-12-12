# Keycloak CI vulnerability policy

## Why

The affected-image CI gate can block unrelated work on inherited Keycloak OS findings when an advisory lists a package fix that is not supported on the pinned vendor image. The run must retain its complete scan evidence so reviewers can distinguish a published package fix from a supported remediation.

## What Changes

- Upload exact-tested-image vulnerability evidence on both passing and blocking runs; classify blocking, no-listed-package-fix, and approved exception findings separately. Reject missing, malformed, or unsafe evidence (A1).
- Deliver exact independently enforced exception authorization in the closing change only, after the separate trusted gate prerequisite is verified. The interim evidence change does not close the feature, and no active exception ships (A2).
- Prove real RPM archive attribution and run the actual trusted verifier end to end for matching approval, denial and recovery, preserving existing required check names, protected branch policy, coverage and unrelated gates (A3).
- Track supported remediation independently and observe new stable vendor candidate digests through an independent advisory workflow that proves each exact landing revision (A4).

## Capabilities

### New Capabilities

- `keycloak-ci-vulnerability-policy`: Evidence, gate classification and scoped authorization for the built Keycloak image, with advisory vendor-remediation discovery.

### Modified Capabilities

None.

## Impact

Teck.Cloud repository-wide CI, its Keycloak image build evidence and weekly security workflow. CI integration owns the gate and verification; an independent reviewer owns exception authorization and a separate remediation owner tracks vendor support. No active exception, protection change, product schema migration, Commerce PR change, release, or deployment is included. Prefer a verified supported fix; unavailable vendor evidence cannot justify an exception. The separate Maven rate-limit failure is unaffected.
