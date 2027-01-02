# Managed PostgreSQL operations

## Purpose

Expose recoverable provisioning progress and grant access only when the purchased product is actually usable.

## ADDED Requirements

### Requirement: Verified readiness and eligibility precede activation
Orders SHALL preserve purchase terms and authorize a durable intent after payment and approval. Provisioning SHALL persist one operation and placement per intent and freeze its required steps. Access SHALL wait for proof of each required service's current target, identity, migration, compatibility, connectivity and purchased protection, plus confirmed entitlement. Workflow success alone SHALL NOT confer access.

#### Scenario: The second database migration fails
- **WHEN** the first database succeeds, the second fails, and a duplicate intent arrives
- **THEN** the operation records the failed service and stage, preserves the first result and original counts, allocates no extra placement and grants no access.
- **AND** authorized retry verifies the first result and resumes missing or failed work; completion delivered more than once cannot duplicate the grant or allocation.

#### Scenario: Payment authority changes while the job runs
- **WHEN** cancellation, expiry or refund supersedes the authorization before activation
- **THEN** delayed readiness cannot activate the purchase, and partial resources are retained or reconciled under the approved policy without an infrastructure action issuing a refund.

#### Scenario: A renewed authorization names the same purchase
- **WHEN** a renewal or reapproval arrives for an existing purchase and intent versions arrive out of order
- **THEN** the system uses the original allocation identity and does not apply an older authorization or issue an additional grant.

### Requirement: Interrupted operations reconcile observed state
The system SHALL persist attempt history, ownership, revision and safe step evidence before presenting a completed operation. Each incompatible change on a placement SHALL be serialized. Retry SHALL reconcile by stable ownership and current revision and reject unrelated resources or stale results. Unknown state SHALL block or quarantine rather than count as success or authorize deletion.

#### Scenario: A workflow exists but submission times out
- **WHEN** the worker stops after submission, the watch expires, or workflow history disappears
- **THEN** restart checks persisted intent, owned resources and current evidence, without duplicate submission or assuming success from missing history.

### Requirement: Customer progress is authoritative and non-disclosing
Authorized users SHALL see authoritative snapshots with state, stage, fixed required count, separate succeeded and failed counts, safe messages, last change and permitted actions. IDs SHALL be opaque and revisions unsigned decimal strings. Revocable order subscriptions SHALL carry only safe hints. Clients SHALL handle resubscribe, stale hints and bounded fallback polling. Inaccessible resources SHALL look absent.

#### Scenario: Overlapping updates around reconnect
- **WHEN** a customer receives stale/duplicate hints, loses the connection and resubscribes
- **THEN** the display does not regress; it applies the newest authorized snapshot after successful resubscription and uses bounded polling while disconnected.

#### Scenario: Subject loses order access
- **WHEN** membership or order visibility is revoked while the connection is open
- **THEN** hints stop under the documented revocation bound, new reads and subscriptions are denied, and no cross-tenant details are disclosed.

### Requirement: Operators diagnose and act with explicit authority
An operator SHALL see only diagnostics authorized for that operation, including failed service/stage, last successful check and correlation. Applicable retry, hold, release, cancellation and recovery actions SHALL require distinct authorization, idempotency key, expected revision and reason; audited action decisions SHALL preserve refund and entitlement workflows. No customer-facing purge or force-activation endpoint is authorized.

#### Scenario: Operator retries with stale or reused inputs
- **WHEN** a permitted operator repeats an accepted action or submits stale/conflicting inputs
- **THEN** an identical request returns the recorded outcome without a duplicate effect; stale revision or changed intent returns a sanitized conflict and performs no additional transition.
