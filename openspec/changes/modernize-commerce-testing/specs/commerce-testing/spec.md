# Commerce acceptance coverage

## Purpose

Preserve observable Commerce purchase, authorization, read/write isolation and durable messaging behavior while test ownership moves to smaller independent boundaries. The versioned Commerce HTTP/OpenAPI and private gRPC contracts remain authoritative for schemas, statuses and errors.

## ADDED Requirements

### Requirement: Authorized purchase across both tiers

The assembled system SHALL retain server-priced purchase and signed entitlement behavior for shared and dedicated placement. Activation SHALL require the existing authoritative payment, approval and placement conditions and SHALL NOT follow from a provider notification alone or an unauthorized decision.

#### Scenario: Shared purchase reaches a scoped signed entitlement

- **WHEN** a scoped customer submits a shared-tier purchase without a replica, authoritative payment is established, and authorized approval and placement complete
- **THEN** the committed price is the server price, the owning customer can retrieve the order through scoped Orders HTTP, and the active signed entitlement identifies the tenant, order, subscription and shared tier.

#### Scenario: Dedicated purchase with replica add-on reaches a scoped signed entitlement

- **WHEN** a scoped customer submits a dedicated purchase with a replica add-on and completes the same authorized payment, approval and placement sequence
- **THEN** the committed server price includes the add-on, the dedicated placement is correct, the owning customer can retrieve the order through scoped Orders HTTP, and the active signed entitlement identifies the tenant, order, subscription, dedicated tier and add-on.

#### Scenario: Notification or unauthorized action cannot activate either tier

- **WHEN** only a provider notification exists, or an unauthorized caller attempts an approval or placement action
- **THEN** the system does not activate the entitlement on that evidence or action.

### Requirement: Tenant and workload separation

Commerce SHALL enforce the documented issuer, audience, authorized party, privilege and tenant requirements at each owning HTTP or gRPC boundary. A gateway SHALL forward only after successful delegated exchange; unauthorized requests SHALL NOT reach protected data or trigger a business side effect.

#### Scenario: Disallowed identity or failed exchange

- **WHEN** a request carries a wrong issuer, audience, authorized party, or insufficient privilege, or its required exchange fails
- **THEN** the owning boundary rejects it using the documented failure, without original-token fallback or downstream data access by the denied caller.

#### Scenario: Foreign tenant cursor versus a valid scoped request

- **WHEN** an authorized caller attempts to use a cursor from another tenant or a different customer subject, then separately requests its own scoped results
- **THEN** no foreign records are returned and the valid request exposes only the permitted tenant and subject records.

#### Scenario: Signed binding does not replace customer access control

- **WHEN** another customer in the same tenant and a customer in a different tenant each request the owner's order
- **THEN** neither caller can retrieve it; the signed entitlement retains the existing tenant/order/subscription binding without adding a customer subject claim.

### Requirement: Durable messages survive restart and outage

A qualifying broker outage and application restart SHALL preserve committed messages in the existing persisted format. Supported recovery SHALL deliver the original durable message, and duplicate delivery SHALL NOT apply a second business mutation.

#### Scenario: Pending prior-version outbox and processed inbox survive change of version

- **WHEN** the prior supported engine processes a durable inbox identity and commits a separate pending outbox record during an outage, the owning primaries are explicitly expanded, and the candidate then starts on the retained state and the recovered broker redelivers the previously processed identity
- **THEN** the original pending message is processed with its identity and payload intact and the duplicate causes no additional business mutation. Existing dead letters remain readable and startup does not alter the schema.

#### Scenario: The earlier engine resumes after the candidate has written durable state

- **WHEN** the candidate is stopped after writing pending and handled messages and the earlier engine starts on the expanded stores with automatic schema changes disabled
- **THEN** the earlier engine recovers the pending message and discards a duplicate without losing committed data, changing the schema or restoring an earlier snapshot.

### Requirement: Primary writes and independent replica reads

Migrations and writes SHALL target the owning primary; configured independent replica reads SHALL observe replay progress without falling back to an unintended write connection or widening tenant scope. Reads that require authoritative current state SHALL retain their documented primary behavior.

#### Scenario: Standby is behind and catches up

- **WHEN** the primary applies its migration and commits a tenant-scoped write while the independent read standby is paused
- **THEN** the configured independent read path remains stale while replay is paused, exposes no other tenant's data and performs no write or migration on the standby; once replay resumes the scoped row becomes visible through that path. The existing behavior when no independent read endpoint is configured is unchanged.

#### Scenario: A stale projection cannot authorize a revoked entitlement

- **WHEN** an eligible projection is stale and the primary has advanced to an ineligible generation
- **THEN** an authoritative entitlement check rejects the old generation, and Licensing does not validate or expose the revoked entitlement as current.
