## ADDED Requirements

### Requirement: Review an isolated preview

The system SHALL open a running checkout's Aspire dashboard through an authenticated Multica link without storing dashboard tokens in the issue.

#### Scenario: Authorized review

- **WHEN** a reviewer opens the dashboard in their browser after Access authentication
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
