# Keycloak CI vulnerability policy

## Why

The affected-image CI gate can block unrelated work on inherited Keycloak OS findings when an advisory lists a package fix that is not supported on the pinned vendor image. The run must retain its complete scan evidence so reviewers can distinguish a published package fix from a supported remediation.

## What Changes

- Upload exact-tested-image vulnerability evidence on both passing and blocking runs; classify blocking, no-listed-package-fix, and approved exception findings separately. Reject missing, malformed, or unsafe evidence (A1). The evidence checkpoint can complete on a findings-red PR; it does not change merge eligibility.
- Deliver exact independently enforced exception authorization in the closing change only. An authenticated decision reaches the existing aggregate without a second native finding veto of the exact approved match, and fresh merge eligibility is proved at the actual merge boundary. The interim evidence change does not close the feature, and no active exception ships (A2). With an empty live policy and a remaining native blocker, production delivery stays held; there is no bootstrap authority in this change.
- Prove exact archive/report/inspect identity, the pinned vendor digest chain and unambiguous RPM joins. Exercise the actual trusted aggregate and merge path for approval, denial and recovery while preserving required check names, protected branch policy, coverage and unrelated gates (A3).
- Track supported remediation independently and observe new stable vendor candidate digests through an independent advisory workflow that proves each exact landing revision (A4).

## Capabilities

### New Capabilities

- `keycloak-ci-vulnerability-policy`: Evidence, gate classification and scoped authorization for the built Keycloak image, with advisory vendor-remediation discovery.

### Modified Capabilities

None.

## Impact

Teck.Cloud repository-wide CI, its Keycloak image build evidence and weekly security workflow. CI integration owns the gate and verification; an independent reviewer owns exception authorization and a separate remediation owner tracks vendor support. No active exception, protection change, product schema migration, Commerce PR change, release, or deployment is included. Prefer a verified supported fix; unavailable vendor evidence cannot justify an exception. The separate Maven rate-limit failure is unaffected.
