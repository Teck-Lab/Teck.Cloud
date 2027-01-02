# commerce-admin-customer-workspace Specification

## Purpose

Let Commerce staff find customers and triage their orders without disclosing data across tenant boundaries in order detail.

## Requirements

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

### Requirement: Gateways discover documents by audience

Each gateway SHALL proxy its own versioned Commerce namespace to Orders and
list only the matching nonempty releases from the private service index.
Business routing SHALL remain independent of discovery. Orders SHALL enforce
the operation permission after delegation.

#### Scenario: An additional release is published

- **WHEN** Orders publishes a new admin release without customer operations
- **THEN** Admin Scalar lists it after refresh, Customer Scalar omits it and neither gateway needs a route or version entry

#### Scenario: Discovery is unavailable

- **WHEN** the service index cannot be fetched
- **THEN** business routes and authorization remain unchanged and neither gateway publishes a combined document

### Requirement: Keycloak authorizes staff operations

Commerce SHALL use the existing Keycloak endpoint role and protected-resource permission for each operation. Staff with read access SHALL be able to discover all active customer organizations without an additional assignment or organization cap. Orders and Licensing SHALL remain isolated from each other's databases.

#### Scenario: Discovery spans multiple pages of organizations

- **WHEN** a reader searches in a realm with more than 32 active customer organizations
- **THEN** all matches are reachable through pagination and disabled organizations are excluded

#### Scenario: Direct links and decisions

- **WHEN** a caller lacks the required role or protected resource permission
- **THEN** the endpoint denies the request before business work, even for an existing order or direct link

#### Scenario: Tenant isolation

- **WHEN** a reader supplies a disabled tenant or another tenant's order identifier
- **THEN** the service returns no order data and performs no mutation

#### Scenario: Directory unavailable

- **WHEN** the directory cannot supply a required page
- **THEN** discovery returns a sanitized dependency error without partial results

### Requirement: Queue decisions stay in order detail

Workspace and queue rows SHALL link to the existing order detail. The queue SHALL not add approval controls, payment overrides, forced readiness or customer impersonation. Staff SHALL be able to use search, filters, pagination and drill-down by keyboard, with status meaning conveyed in text.

#### Scenario: Staff act through the original detail surface

- **WHEN** a scoped operator reaches order detail from a queue row
- **THEN** an authorized decider uses the existing decision action with its existing audit record; a read-only operator cannot perform it or submit placement evidence.
