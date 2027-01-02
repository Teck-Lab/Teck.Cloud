# Commerce Admin reporting delta

## MODIFIED Requirements

### Requirement: Staff can find a customer workspace
Commerce Admin SHALL allow authorized staff to browse active customer organizations without a required search term, optionally search by display name, or find an order by exact ID. Each result SHALL use the immutable Keycloak organization UUID and display name. Workspace SHALL show a bounded recent-order list with recorded subscription reference and order activation state where available.

#### Scenario: Name search distinguishes matching organizations and opens an empty workspace
- **WHEN** a permitted staff member browses multiple pages, optionally searches for similar display names, and opens an active organization with no orders
- **THEN** active rows are identifiable by UUID, disabled organizations are not exposed, continuation does not rely on unique display names, and the workspace shows an empty recent-order list.

#### Scenario: Exact order lookup opens the owning organization
- **WHEN** a permitted reader enters an exact order UUID for an active organization
- **THEN** the result leads to that organization, not a tenant selected by a default or a client-supplied hint.
- **AND** an unknown order or a disabled/deleted owner has the same not-found response and exposes no historical details.

### Requirement: Staff can page a filtered order work queue
Commerce Admin SHALL provide a bounded, paginated queue, counts and dashboard groupings for authorized operations across active customer organizations. Orders reporting SHALL evaluate status, age, ordering, continuation and aggregation in its read database, without a separate business query per organization. It SHALL preserve soft deletion, read-replica behavior and separate authorization for scoped detail and writes.

#### Scenario: Transient and terminal readiness outcomes differ
- **WHEN** the queue contains a paid order pending approval, approved paid orders waiting on verification or a grant, and an approved paid order with current terminal activation failure
- **THEN** filters and grouped counts separate the three groups; retryable readiness is not terminal failure and ready, rejected and unpaid orders are not presented as requiring one of these actions.

#### Scenario: Age and status apply before paging
- **WHEN** authorized staff page with fixed status and age filters over unchanged matching orders, including equal creation timestamps and soft-deleted orders or inactive owners
- **THEN** pages respect the filters and bound, neither repeat nor omit an eligible row, and counts exclude every ineligible row.
- **AND** a required directory or reader failure returns a sanitized unavailable result, not partial or unauthorized results or a silent primary fallback.
