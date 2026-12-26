# identity-browser-diagnostics Specification

## Purpose

Give maintainers enough safe evidence to investigate native identity browser test failures without exposing authentication data.

## Requirements

### Requirement: Native error failures provide safe diagnostics

When the native identity error assertion's browser wait fails, the test harness SHALL report the failed stage and allowlisted page or navigation classifications, marking missing observations as unavailable. It SHALL preserve a timeout as a failure and SHALL NOT emit raw URLs, query or fragment values, page content, credentials, or raw browser exceptions.

#### Scenario: An unexpected page is observable

- **WHEN** the current page can be classified but it does not satisfy the native error wait before the deadline
- **THEN** the test fails with a timeout, the native-error stage, and the safe final-page classification without raw browser data

#### Scenario: Navigation evidence is missing or belongs to another submission

- **WHEN** the browser wait fails without attributable response evidence for the current submission
- **THEN** the diagnostic does not claim a response from another submission and marks unknown evidence as unavailable

### Requirement: Native error assertions retain their security and cancellation semantics

The harness SHALL retain the expected native page and error marker, reject the callback path, keep the existing 20-second browser wait budget in the real flow, and honor runner or caller cancellation without converting it into a browser failure.

#### Scenario: A removed WebAuthn credential cannot authenticate

- **WHEN** the existing browser flow signs in after removal of the registered WebAuthn credential
- **THEN** it observes the expected native error page and error marker and does not reach the callback path

#### Scenario: The wait is canceled

- **WHEN** caller or runner cancellation is requested before or during the native error wait
- **THEN** the test harness honors cancellation and does not report it as an authentication or browser failure
