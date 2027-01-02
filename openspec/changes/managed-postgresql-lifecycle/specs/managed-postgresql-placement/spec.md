# Managed PostgreSQL placement

## Purpose

Separate ownership of commercial records from physical database placement, while isolating access to each authorized product and service.

## ADDED Requirements

### Requirement: Purchase identity and storage profile remain distinct
Platform databases SHALL remain fixed and service-owned. Shared products SHALL isolate tenant rows. Each new automated dedicated purchase SHALL have its own CloudNativePG cluster and database-infrastructure namespace for its required service databases, not dedicated application replicas. The server SHALL derive placement from purchased, versioned terms and preserve historic classification, terms, identity and access.

#### Scenario: An organization buys two dedicated products and uses shared storage
- **WHEN** one organization holds a shared instance and two dedicated purchases and one purchase requires two service databases
- **THEN** the shared instance remains row-isolated, the two purchases have distinct clusters, the required databases are isolated by service, and Orders and Licensing records stay in their respective fixed databases.

#### Scenario: A legacy order still uses its recorded classification
- **WHEN** a legacy `dedicatedDatabase` order is read after the new offering launches
- **THEN** its historical classification, immutable commercial terms and existing supported placement remain unchanged.

### Requirement: Runtime resolves only an authorized active binding
Resolve at most one active placement per environment, organization, product instance and service. The system SHALL independently verify service and product authority, pin one target per unit of work, and fail closed on invalid scope, revision, credentials or compatibility without substituting a target. Writes and consistency-sensitive reads SHALL use the primary; only eligible stale-tolerant reads MAY use a configured healthy replica.

#### Scenario: A valid organization token identifies the wrong product or service
- **WHEN** a caller supplies another product instance or requests a different service's binding
- **THEN** lookup is denied without returning connection metadata or opening a database session.

#### Scenario: An old writer misses invalidation
- **WHEN** a move or restore advances the placement while an old worker or request holds the prior revision
- **THEN** no stale write commits on the source, and other products and tenants on a shared source can continue writing.

#### Scenario: A replacement has two service databases
- **WHEN** one replacement database is verified but another is incomplete
- **THEN** the purchase cannot switch to a mixed generation, and no service serves the unapproved replacement.

### Requirement: Credentials enforce service and workload isolation
The system SHALL separate runtime, reader when required, migrator and bootstrap/backup/recovery authority. Runtime identity SHALL lack DDL and access to other service databases. Credential values SHALL not appear in business storage, events, workflows, telemetry or UI. Rotation SHALL update new connections without expanding privileges; bounded pool retirement SHALL prevent stale access.

#### Scenario: Rotation during ordinary use
- **WHEN** a scoped runtime password rotates and a new connection is forced during traffic
- **THEN** the new password works, the retired password cannot open a new connection, established sessions follow the declared drain/revocation policy, and other targets remain isolated.

#### Scenario: The runtime presents its own principal to the credential authority
- **WHEN** the principal accesses two same-service purchases and another service directly at the credential boundary
- **THEN** access matches its explicitly approved scope, never crosses services or roles, and is restricted to the bound purchase if placement delegation is required.

#### Scenario: Credential authority or directory is unavailable
- **WHEN** a credential or binding can no longer be proved current after its validity expires
- **THEN** new work fails without leaking secrets, using expired authorization, or falling back to another database.
