# commerce-product-identity Specification

## Purpose

Give Commerce consumers a stable way to identify a product family independently of how it was offered or deployed, and preserve that identity in order history.

## Requirements

### Requirement: Product family in the catalog

Commerce SHALL publish a stable, opaque `productFamilyId` in the v1 catalog independently of `offerId`, price, display name and deployment tier. An eligible replica add-on belongs to the same family as its PostgreSQL base offer.

#### Scenario: Both PostgreSQL tiers belong to the same family

- **WHEN** an authorized consumer lists shared and dedicated PostgreSQL offers for eligible tenants
- **THEN** each offer has `productFamilyId: "postgresql"` while their distinct offer IDs, tier, base price and currency retain their existing meaning
- **AND** `replicaReadAccess` has that same family where eligible and is absent where ineligible.

### Requirement: Purchased family in order history

The updated checkout writer SHALL capture the family server-side on each new order. Authorized Admin and customer v1 responses SHALL expose the captured family without consulting the current catalog. An order without a captured family SHALL remain readable and report a family only if established by historical facts.

#### Scenario: Mixed-version checkout writers

- **GIVEN** prior checkout writers can still commit during transition or rollback
- **THEN** orders they write without a captured family follow the historical rule
- **AND** guaranteed capture begins only after those writers are removed from write traffic and their in-flight writes drain.

#### Scenario: Offer is renamed or retired after purchase

- **GIVEN** a PostgreSQL order was placed with an eligible offer
- **WHEN** that offer is renamed or removed from the current catalog
- **THEN** authorized order reads and idempotent checkout replays still report its original family, opaque offer ID, tier, add-ons and total
- **AND** an unavailable offer still cannot be used to create a fresh checkout.

#### Scenario: Orders without captured family

- **WHEN** an authorized consumer reads an order with no captured family whose immutable purchase facts identify a historical PostgreSQL offer unambiguously
- **THEN** the response reports `postgresql`
- **AND** where the facts are missing, unmatched or ambiguous, including when either bound of a claimed historical interval is unproven, the family is absent rather than guessed and the rest of the order remains available.

### Requirement: Read-only staff views

Authorized staff SHALL be able to select a tenant, see the family of its currently advertised offers in Admin, and see the purchased family on Admin order list and detail views. Admin SHALL distinguish unavailable historical identity from a known family in readable text and SHALL NOT expose offer mutation controls.

#### Scenario: Staff inspects a tenant catalog and its order

- **WHEN** an authorized staff reader selects a tenant and opens Offers or that tenant's Orders
- **THEN** Offers shows the family separately from offer, deployment tier and price, and Orders shows the purchased family rather than the current offer's classification
- **AND** both views can be read and navigated by keyboard and do not rely on color alone to convey family or state.

#### Scenario: Staff catalog scope is not authorized

- **WHEN** an anonymous, customer or insufficiently privileged caller attempts to read staff offers, or the requested tenant cannot be admitted
- **THEN** the request fails under the existing Admin error and authorization conventions without returning catalog data or evaluating offers for an unauthorized tenant.

#### Scenario: Staff catalog is unavailable within its response contract

- **WHEN** an authorized staff read cannot load the tenant directory or cannot represent the eligible offers within the agreed 1-20 offer envelope
- **THEN** Orders returns a sanitized `503 dependency_unavailable` Problem Details response and Admin forwards that response without a partial catalog
- **AND** the staff response limit does not truncate choices or change purchase eligibility.

### Requirement: Existing purchases remain compatible

Family identity SHALL be read-only metadata and SHALL NOT change request shapes, price calculation, add-on eligibility, idempotency, checkout, placement or licensing behavior for shared or dedicated PostgreSQL.

#### Scenario: Shared and dedicated purchase journeys

- **WHEN** customers complete the existing shared and eligible dedicated checkout journeys
- **THEN** the existing prices, add-on eligibility, payment, approval, activation and license behavior still apply without supplying a family identifier in the purchase request.
