# Keycloak Exception Merge Authority

## Purpose

Require independent, current merge authorization and exact inherited image evidence for proposed Keycloak vulnerability exceptions.

## ADDED Requirements

### Requirement: Independent current merge authorization

An inherited Keycloak exception SHALL require an authenticated decision from a verifier pinned outside candidate control. The decision SHALL bind the exact repository, PR, target, head, base and tested checkout, policy and verifier revisions, and scanned image evidence. Protected merge admission SHALL require both existing exact-head checks and reject the decision unless those inputs and the independent review, revocation state and UTC expiry are current at admission.

#### Scenario: An independently approved exact build can merge

- **WHEN** an independently approved exact build has valid current evidence and all required checks succeed
- **THEN** the authorized merge path permits it while required checks remain enforced.

#### Scenario: Green checks do not authorize a stale decision

- **WHEN** the current base, policy revision, approval or revocation state no longer matches, the authority is unavailable, or time reaches expiry
- **THEN** the protected merge path denies the merge even if the cached checks stay green.

#### Scenario: Fresh proof permits recovery

- **WHEN** independently approved current inputs and fresh checks produce a new valid decision
- **THEN** protected merge admission can reconsider that candidate without reusing the stale decision.

### Requirement: Exact inherited finding evidence

The verifier SHALL preserve unmodified scan reports and require trusted exact archive and image identity, frozen scanner databases, pinned vendor digest, platform, unique installed RPM and inherited layer provenance before approving a finding. Absent, malformed, ambiguous, or unmatched evidence SHALL block.

#### Scenario: An attested inherited finding matches exactly

- **WHEN** real candidate and base scans and verified archive evidence match every blocking row to its independently approved CVE, vendor digest, platform, RPM and inherited layer
- **THEN** the verifier can permit that candidate without editing the reports.

#### Scenario: A different or additional finding stays blocking

- **WHEN** one row does not match, provenance is ambiguous or a required scan or attestation is missing
- **THEN** the verifier denies the candidate rather than editing reports or claiming no target.

#### Scenario: An unaffected change is independently agreed

- **WHEN** the protected verifier and CI independently conclude that Keycloak was not affected for the same checkout
- **THEN** the verifier may permit a no-target result without image evidence
- **AND** if either selection failed or differs, no such permit is valid.
