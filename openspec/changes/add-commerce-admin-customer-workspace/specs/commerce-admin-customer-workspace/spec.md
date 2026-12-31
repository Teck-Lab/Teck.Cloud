# Commerce Admin customer workspace

## Purpose

Let Commerce staff find customers and triage their orders without disclosing data outside the operator's assigned organizations.

## ADDED Requirements

### Requirement: Staff can find a customer workspace

Commerce Admin SHALL allow authorized staff to find active customer organizations by display name or an order by exact ID. Both paths SHALL use the organization's canonical Keycloak UUID and display name. Workspace SHALL show a bounded recent-order list with recorded subscription reference and order activation state where available.

#### Scenario: Name search distinguishes matching organizations and opens an empty workspace

- **WHEN** staff enter a case-insensitive substring that matches two distinct authorized canonical organization names
- **THEN** results identify both by their own UUID and name, and opening the result for an organization with no orders shows that organization's workspace with an empty recent-order list.

#### Scenario: Exact order lookup opens the owning organization

- **WHEN** staff enter an exact order UUID for an active organization they can access
- **THEN** the result leads to that organization, with its recent orders and available subscription or activation information, rather than a tenant selected by a default or a client-supplied hint.

### Requirement: Staff can page a filtered order work queue

Commerce Admin SHALL show a bounded, paginated queue scoped to the operator's authorized organizations. It SHALL distinguish awaiting approval, paid but not ready, and terminal activation failure. The age filter SHALL use elapsed time since the order was created, not time since its latest update.

#### Scenario: Transient and terminal readiness outcomes differ

- **WHEN** the queue contains a paid order pending approval, approved paid orders waiting on verification or a grant, and an approved paid order with current terminal activation failure
- **THEN** the status filter separates the three groups; retryable readiness does not appear as terminal failure and ready, rejected and unpaid orders are not presented as requiring one of these actions.

#### Scenario: Age and status apply before paging

- **WHEN** staff page with fixed status and age filters over unchanged matching orders, including equal creation timestamps
- **THEN** every page respects both filters and the size limit, uses a deterministic order, and neither repeats nor omits a match. Changing filters starts a new page sequence.

### Requirement: Staff cannot discover or act on unauthorized tenants

The system SHALL require explicit staff authorization, apply organization access before matching and paging, and recheck tenant access on workspace and order-detail requests. Existing actions SHALL also retain their operation-specific permissions and authenticated audit attribution.

#### Scenario: Limited access and indistinguishable no-match results

- **WHEN** an authenticated operator assigned only to organization A looks up the name or exact order ID of organization B or pages the queue
- **THEN** results and pagination reveal no B data, and an exact-ID lookup of an out-of-scope order has the same response as a nonexistent order.

#### Scenario: Revoked staff grants do not survive in an existing session

- **WHEN** a still-authenticated operator loses an organization assignment and sends a new direct detail, decision or placement-evidence request for that organization
- **THEN** Commerce denies access before directory lookup, protected reads, or dispatch.

#### Scenario: A guessed link or stale result does not confer access

- **WHEN** the operator opens a link for B directly or reuses a workspace, order-detail or continuation link after losing its tenant grant
- **THEN** Commerce denies access without returning protected data, and cannot use a cursor to widen the current scope.

#### Scenario: Staff catalog requires the same tenant read assignment

- **WHEN** a staff reader has the catalog role and resource authorization but lacks or loses the tenant read assignment and requests that tenant’s catalog through Admin Gateway or direct Orders
- **THEN** Commerce denies access before directory lookup or catalog dispatch, even with a still-valid session. An authorized active tenant continues to receive its existing advertised catalog.

#### Scenario: Missing authorization authority fails closed

- **WHEN** the server cannot determine a trustworthy grant set or verify the applicable organization authority due to service failure
- **THEN** Commerce returns temporary unavailability and does not substitute broader, partial, cached-stale or empty-success results for the failed check.

### Requirement: Queue decisions stay in order detail

Workspace and queue rows SHALL link to the existing order detail. The queue SHALL not add approval controls, payment overrides, forced readiness or customer impersonation. Staff SHALL be able to use search, filters, pagination and drill-down by keyboard, with status meaning conveyed in text.

#### Scenario: Staff act through the original detail surface

- **WHEN** a scoped operator reaches order detail from a queue row
- **THEN** an authorized decider uses the existing decision action with its existing audit record; a read-only operator cannot perform it or submit placement evidence.
