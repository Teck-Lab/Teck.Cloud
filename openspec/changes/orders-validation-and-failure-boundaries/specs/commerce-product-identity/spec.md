# Commerce product identity setup

## ADDED Requirements

### Requirement: Validate configured offer families and prices before service readiness

After existing Orders catalog configurations have been prepared, Orders SHALL reject missing or malformed offer family IDs and invalid base or add-on prices during startup rather than defaulting a missing family. Family IDs remain opaque; prices retain the existing minor-unit bounds and currency contract. This policy SHALL NOT classify legacy orders or impose Admin display caps on customer selection.

#### Scenario: Explicit valid configuration replaces a compatible legacy configuration

- **GIVEN** configuration owners add the existing intended family to each offer without changing IDs, amounts, currency or tier eligibility
- **WHEN** Orders starts with the prepared configuration
- **THEN** the existing shared and dedicated purchases, eligible replica, stored purchase facts and replay responses remain unchanged.

#### Scenario: Missing family or invalid money reaches startup

- **WHEN** an active catalog has an omitted or malformed family or an invalid configured minor-unit amount or currency
- **THEN** Orders fails startup with a safe configuration diagnostic and does not start serving an invalid catalog
- **AND** an order whose historical family is unproven remains unknown when read under valid configuration.

#### Scenario: Eligible offers exceed the Admin response limits

- **WHEN** Orders can serve the configured offers for purchase but the eligible list cannot fit the staff response envelope
- **THEN** Admin receives the existing sanitized 503 without a partial catalog, and otherwise eligible offers remain selectable by customers.
