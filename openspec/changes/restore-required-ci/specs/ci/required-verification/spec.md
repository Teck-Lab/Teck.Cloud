# Required CI verification

## Purpose

Required CI checks detect credentials in reachable history and prove the pinned identity image works in the full Kubernetes test environment.

## ADDED Requirements

### Requirement: Full-history secret scanning

The required security gate SHALL scan full reachable Git history, accept valid scanner ignore configuration without warnings, and fail on any unresolved secret finding. It SHALL retain redaction and SHALL NOT use broad exceptions or disclose credential material in evidence.

#### Scenario: Clean full-history scan

- **WHEN** a full checkout has valid ignore configuration and no unresolved findings
- **THEN** the history scan succeeds without invalid-ignore warnings

#### Scenario: Synthetic finding exists only in history

- **WHEN** the current tree is clean but a recognized synthetic test credential remains in an earlier reachable commit
- **THEN** the same scanner reports a finding and returns a nonzero result

#### Scenario: Exposure remains unresolved

- **WHEN** a real or possibly real credential remains a scanner finding
- **THEN** the gate fails and its public evidence does not disclose the credential

### Requirement: Throttling-resilient identity image build

The Keycloak theme image build SHALL use a bounded Maven Central mirror fallback after upstream HTTP 429 responses while retaining pinned build inputs and integrity verification. The full Kubernetes lane SHALL exercise the built candidate rather than substitute a different image or skip its suite when selected.

#### Scenario: Central resolves pinned dependencies normally

- **WHEN** Central serves the expected dependency and replacement artifact bytes
- **THEN** the build produces the optimized Keycloak image with its theme JAR without selecting the fallback

#### Scenario: Central repeatedly throttles dependency resolution

- **WHEN** Central repeatedly responds HTTP 429 and the configured mirror serves the same intact pinned artifacts
- **THEN** the build switches to the mirror once and produces an optimized Keycloak image containing the theme JAR

#### Scenario: Neither endpoint can resolve dependencies

- **WHEN** Central and its mirror both throttle the same needed dependency
- **THEN** the build fails after the bounded fallback and does not produce a candidate image

#### Scenario: Maven dependency checksum fails

- **WHEN** a Maven dependency response has a mismatching checksum
- **THEN** the build fails without switching endpoints or producing an image

#### Scenario: Pinned Guava checksum fails

- **WHEN** Guava is returned successfully but its bytes differ from the pinned SHA-256
- **THEN** the build fails before it can copy the replacement into an image

#### Scenario: Only the primary Guava request is throttled

- **WHEN** Maven resolves dependencies from Central and the primary Guava request returns HTTP 429
- **THEN** only Guava retries once on the mirror, and the build succeeds only with the unchanged pinned checksum

#### Scenario: Primary returns a permanent non-throttling error

- **WHEN** the primary dependency request fails with HTTP 403 rather than 429
- **THEN** the build fails without selecting the mirror

#### Scenario: Full Kubernetes verification

- **WHEN** full KIND verification is selected for the repair candidate or its landed revision, including a resolver change on a PR or main push with an empty Nx affected selection
- **THEN** CI builds and uses the identity image and runs the full Kubernetes suite to a nonempty result on the exact candidate source tree or landed commit
