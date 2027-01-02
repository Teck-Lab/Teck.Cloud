# Managed PostgreSQL operations

## Purpose

Expose recoverable provisioning progress and grant access only when the purchased product is actually usable.

## ADDED Requirements

### Requirement: Verified readiness and eligibility precede activation
Orders SHALL preserve purchase terms and authorize a durable intent after payment and approval. Provisioning SHALL keep one allocation per purchase selection and freeze each operation's required steps. Access SHALL wait for evidence of the required services' current target identities, migrations, compatibility, connectivity and protection, plus confirmed entitlement. Workflow success alone SHALL NOT confer access.

#### Scenario: The second database migration fails
- **WHEN** the first database succeeds, the second fails, and a duplicate intent arrives
- **THEN** the operation records the failed service and stage, preserves the first result and original counts, allocates no extra placement and grants no access.
- **AND** authorized retry verifies the first result and resumes missing or failed work; completion delivered more than once cannot duplicate the grant or allocation.

#### Scenario: Payment authority changes while the job runs
- **WHEN** cancellation, expiry or refund supersedes the authorization before activation
- **THEN** delayed readiness cannot activate the purchase, and partial resources are retained or reconciled under the approved policy without an infrastructure action issuing a refund.

### Requirement: Cancellation and retirement take precedence
A cancelled operation SHALL be terminal. A newer Orders authorization MAY start a successor operation using the same allocation only if the purchase remains eligible and retirement has not begun. A retired purchase SHALL NOT reopen. Readiness SHALL match the current authorization, placement generation and applicable operation revision.

#### Scenario: Cancellation wins a race with readiness
- **WHEN** cancellation is accepted before the guarded activation transition and readiness arrives afterward
- **THEN** the cancelled operation stays terminal and no grant is issued for the superseded authorization.

#### Scenario: A renewed authorization names the same purchase
- **WHEN** a valid newer authorization arrives for an eligible, non-retiring purchase after a cancelled operation
- **THEN** a successor can reconcile the same allocation, without reopening the cancelled operation or granting access from an older result.

#### Scenario: Retirement has begun before reauthorization
- **WHEN** a delayed or newer authorization arrives after the retirement gate closes
- **THEN** the existing purchase remains fenced and no successor, second allocation or grant is created.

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

#### Scenario: A late hint for a previous operation has a larger revision
- **WHEN** a successor is current and the client receives an older operation's hint with a larger revision number
- **THEN** the client compares revisions only within an operation and continues to show the authoritative current operation.

#### Scenario: Subject loses order access
- **WHEN** membership or order visibility is revoked while the connection is open
- **THEN** hints stop under the documented revocation bound, new reads and subscriptions are denied, and no cross-tenant details are disclosed.

### Requirement: Operators diagnose and act with explicit authority
An operator SHALL see only diagnostics authorized for that operation, including failed service/stage, last successful check and correlation. Applicable retry, hold, release, cancellation and recovery actions SHALL require distinct authorization, idempotency key, expected revision and reason; audited action decisions SHALL preserve refund and entitlement workflows. No customer-facing purge or force-activation endpoint is authorized.

#### Scenario: Operator retries with stale or reused inputs
- **WHEN** a permitted operator repeats an accepted action or submits stale/conflicting inputs
- **THEN** an identical request returns the recorded outcome without a duplicate effect; stale revision or changed intent returns a sanitized conflict and performs no additional transition.
