## ADDED Requirements

### Requirement: Scope backend checks by verified impact

CI SHALL preserve tooling checks on preview changes and select backend suites from verified project ownership and transitive impact.

#### Scenario: Preview tooling

- **WHEN** only preview scripts, tooling tests and documentation change
- **THEN** tooling checks run without scheduling unrelated backend or identity tests

#### Scenario: Affected service

- **WHEN** changed service source has a known owner and affected tests
- **THEN** the matrix includes affected consumers even if their Nx names differ from their project names

#### Scenario: Uncertain input

- **WHEN** a shared input changes or ownership is uncertain
- **THEN** all backend suites remain selected or planning fails explicitly
