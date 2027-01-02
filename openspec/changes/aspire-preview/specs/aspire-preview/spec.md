## ADDED Requirements

### Requirement: Review an isolated preview

The system SHALL open a running checkout's Aspire dashboard through an authenticated private Multica link without storing dashboard tokens in the issue.

#### Scenario: Authorized review

- **WHEN** a reviewer opens the dashboard in their browser on an authorized WARP device with both UIs active
- **THEN** the dashboard links reach the checkout's storefront, admin, identity and API documentation using HTTPS, with tenant checks intact; fresh managed WARP previews use seeded password-only staff sign-in by default, MFA is an explicit `admin-mfa` environment opt-in, and the launcher rejects a mismatched MFA attachment instead of reusing a password-only run

#### Scenario: Reject retired numbered runs

- **WHEN** the launcher or AppHost receives a numbered preview ID such as `1` or `2`, or a legacy `tecklab.dk` hostname
- **THEN** it rejects the run instead of falling back to a numbered hostname, legacy certificate route or password-only slot

#### Scenario: Anonymous request

- **WHEN** a visitor lacks preview authorization
- **THEN** no dashboard, application response or credential is disclosed

### Requirement: Independent lifecycle

A preview SHALL release only its own routes and resources when stopped or expired.

#### Scenario: Start a UI independently

- **WHEN** a user starts Admin or Storefront alone
- **THEN** the backend, selected gateway and UI start without starting the other gateway or UI

#### Scenario: Share a checkout

- **WHEN** the other UI or Backend is started in the same checkout
- **THEN** the environments share one backend until the last environment stops

#### Scenario: Run multiple checkouts

- **WHEN** another checkout starts with worker capacity available
- **THEN** it gets fresh dynamic WARP hostnames without a preallocated slot

#### Scenario: Stop one preview

- **WHEN** one active preview run ends
- **THEN** its entry stops working and the other preview stays reachable
