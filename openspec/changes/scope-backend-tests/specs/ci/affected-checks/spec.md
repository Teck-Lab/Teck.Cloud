## ADDED Requirements

### Requirement: Scope backend checks by verified impact

CI SHALL preserve tooling checks on preview changes and select backend suites from verified project ownership and transitive impact.

#### Scenario: Preview tooling

- **WHEN** only preview scripts, tooling tests and documentation change
- **THEN** tooling checks run without scheduling unrelated backend or identity tests

#### Scenario: Affected service

- **WHEN** changed service source has a known owner and affected tests
- **THEN** the matrix includes affected consumers even if their Nx names differ from their project names

#### Scenario: Shared inputs

- **WHEN** a shared input changes
- **THEN** only suites affected through the Nx graph run

#### Scenario: Candidate contracts

- **WHEN** a PR adds Commerce candidate examples, a candidate OpenAPI document and updates their verifier and tests
- **THEN** the Commerce contract tooling suite runs without backend or identity tests

#### Scenario: Invalid graph

- **WHEN** project roots are ambiguous or a backend test project lacks its expected target
- **THEN** planning fails explicitly
