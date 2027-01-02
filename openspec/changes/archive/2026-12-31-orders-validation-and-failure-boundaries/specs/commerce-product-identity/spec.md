# Commerce product identity setup

## ADDED Requirements

### Requirement: Validate configured offer families and prices before service readiness

After existing Orders catalog configurations have been prepared, Orders SHALL reject missing or malformed offer family IDs and invalid base or add-on prices during startup rather than defaulting a missing family. Family IDs remain opaque; prices retain the existing minor-unit bounds and currency contract. This policy SHALL NOT classify legacy orders or impose Admin display caps on customer selection.

#### Scenario: Explicit valid configuration replaces a compatible legacy configuration

- **GIVEN** configuration owners add the existing intended family to each offer without changing IDs, amounts, currency or tier eligibility
- **WHEN** Orders starts with the prepared configuration
- **THEN** the existing shared and dedicated purchases, eligible replica, stored purchase facts and replay responses remain unchanged.

#### Scenario: A malformed entry cannot be silently dropped

- **WHEN** startup configuration contains a malformed offer or add-on alongside valid choices, including blank required identifiers or display names, missing or malformed family, or invalid, nonnumeric or overflowing money
- **THEN** Orders fails startup with a safe key and reason, without echoing the configured value or serving a partial catalog.

#### Scenario: A well-formed offer has an unrecognized tier

- **WHEN** an otherwise well-formed offer names an unrecognized tier alongside eligible known-tier offers
- **THEN** Orders still starts and serves the eligible known-tier offers without advertising the unsupported entry
- **AND** a fresh selection of the skipped offer still receives the existing unsupported-option response, while existing order reads and same-key replay are unchanged.

#### Scenario: A ready host serves catalog reads and selection

- **WHEN** Orders starts with prepared configuration and handles catalog reads or purchase selection for eligible tenants
- **THEN** those operations use the same validated catalog snapshot built at startup and evaluate current tenant eligibility without reparsing configuration
- **AND** unproven historical family stays unknown and saved purchase facts remain unchanged.

#### Scenario: Eligible offers exceed the Admin response limits

- **WHEN** Orders can serve the configured offers for purchase but the eligible list cannot fit the staff response envelope
- **THEN** Admin receives the existing sanitized 503 without a partial catalog, and otherwise eligible offers remain selectable by customers.
