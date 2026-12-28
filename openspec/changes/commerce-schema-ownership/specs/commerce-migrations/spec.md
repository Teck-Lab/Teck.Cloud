## ADDED Requirements

### Requirement: Explicit service schema provisioning

The migration process SHALL provision the service's business tables with EF Core and its message store with Wolverine using only the primary database. Ordinary service startup SHALL leave schema unchanged.

#### Scenario: Repeat migration

- **WHEN** an operator runs the migration process twice with pending messages
- **THEN** the business history and message data survive and no Wolverine entry is added to EF history

#### Scenario: Write model changes without scaffolding

- **WHEN** a write model differs from its latest snapshot
- **THEN** the backend CI check fails
