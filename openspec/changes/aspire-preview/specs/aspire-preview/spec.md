## ADDED Requirements

### Requirement: Review an isolated preview

The system SHALL open a running checkout's Aspire dashboard through an authenticated Multica link without storing dashboard tokens in the issue.

#### Scenario: Authorized review

- **WHEN** a reviewer opens the running environment after Access authentication
- **THEN** the dashboard links reach the checkout's storefront, admin, identity and API documentation using HTTPS, with staff assurance and tenant checks intact

#### Scenario: Anonymous request

- **WHEN** a visitor lacks preview authorization
- **THEN** no dashboard, application response or credential is disclosed

### Requirement: Independent lifecycle

A preview SHALL release only its own routes and resources when stopped or expired.

#### Scenario: Capacity exhausted

- **WHEN** two slots are already occupied and another launch is requested
- **THEN** the new launch fails without replacing either existing environment

#### Scenario: Stop one preview

- **WHEN** one of two active previews ends
- **THEN** its entry stops working and the other preview stays reachable

### Requirement: Follow an issue in Steel

The reviewer SHALL be able to interact with the same disposable browser as the agent from a declared Multica environment.

#### Scenario: Two active checkouts

- **WHEN** two trusted checkouts start browser previews
- **THEN** each opens a different browser with its own tabs, cookies and Commerce origins
- **AND** stopping one disconnects its stream and leaves the other running

#### Scenario: Organization review

- **WHEN** another Teck-Lab member authenticates with GitHub through Cloudflare Access
- **THEN** the member can open either active preview and interact with its browser

#### Scenario: Denied access

- **WHEN** a nonmember requests any preview or a client requests a stale cast
- **THEN** it receives no browser or Commerce content
