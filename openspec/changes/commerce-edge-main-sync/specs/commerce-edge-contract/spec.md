# Commerce Edge Contract

## Purpose

Preserve the Commerce v1 contract while defining the authenticated edge, private catalogue, and private v2 service routing boundaries.

## ADDED Requirements

### Requirement: Published Commerce v1 wire remains compatible

The provider SHALL retain the published paths, schemas, examples, statuses, media types, and broker event contracts for both PostgreSQL tiers. The published v1 licence event routes SHALL retain `application/json`, message identity, payload fields, and deduplication semantics.

#### Scenario: Consumers use the published shared and dedicated examples

- **WHEN** consumers use the published catalog, basket, checkout, order, staff decision, placement evidence, or licence example for either tier
- **THEN** the example still validates against its published schema and unchanged response contract

#### Scenario: Approved prose or structural edit is checked

- **WHEN** an approved documentation-only leaf changes without changing the contract
- **THEN** the production verifier accepts the edit
- **WHEN** an unapproved description, example value, schema, operation, or route changes
- **THEN** the production verifier rejects the change using its published structural digest pins
- **AND** the structural projection retains every parsed own key except the existing approved prose leaves

#### Scenario: Topology rejects duplicate members

- **WHEN** a syntactically valid topology JSON object at any depth contains a duplicate decoded member name
- **THEN** the verifier rejects it before topology validation and identifies the member location
- **AND** separate objects may reuse a member name

#### Scenario: Invalid topology syntax takes precedence

- **WHEN** topology JSON has invalid syntax, even if a duplicate member was encountered
- **THEN** the verifier reports `edge-topology.json: invalid JSON`, not a duplicate-member diagnostic

#### Scenario: Invalid topology object shape identifies its location

- **WHEN** syntactically valid topology JSON has a non-object where a topology object is required
- **THEN** the verifier reports a contextual file and location assertion, not a native TypeError

#### Scenario: Non-string topology route fields identify the field and location

- **WHEN** a syntactically valid topology route has the expected keys but its `method` or `path` is not a string
- **THEN** the verifier rejects it with `edge-topology.json routes[<index>] method must be a string` or `edge-topology.json routes[<index>] path must be a string`, naming the offending field and route index instead of raising a native TypeError

#### Scenario: Malformed Problem example identifies its mount

- **WHEN** a mounted Problem example resolves to a non-object body
- **THEN** the verifier rejects it and names the operation, response status and example slot

#### Scenario: Production verification cannot select alternate structural pins

- **WHEN** a caller supplies a verifier argument
- **THEN** the production verifier rejects it before fixture validation and does not replace the published pins; it exits 1 with empty stdout and exact stderr `Usage: node tools/verify-commerce-contract.mjs (no arguments accepted)` followed by LF
- **AND** imported semantic tests may use in-memory fixture pins without changing the production language or wire contract

### Requirement: The Commerce edge authorizes and forwards the service-owned result

The customer and staff edges SHALL accept only the corresponding realm and audience, apply the declared permissions, and preserve service-owned tenant and subject scoping and published status and media types.

#### Scenario: Read an untouched authenticated basket

- **WHEN** a caller with matching realm, audience, tenant and subject reads an untouched basket
- **THEN** the service returns `200` with the published empty representation; the edge does not invent a basket `404`

#### Scenario: Reject an unauthorized staff action

- **WHEN** a customer token reaches the staff edge, or the staff caller lacks permission for a staff action
- **THEN** the request is denied at the appropriate boundary and no order decision changes; the gateway checks the named route role for admission, and Orders independently checks that role before resolving tenant scope
- **AND** the edge does not resolve or authorize the tenant; Orders does so only after independent role enforcement

#### Scenario: Upstream result is not safe to forward

- **WHEN** an upstream success body is malformed, carries a Problem, or does not match the declared contract, or the upstream Problem status disagrees with the HTTP status
- **THEN** the edge returns sanitized `503 dependency_unavailable` rather than forwarding the body
- **AND** static contract fixtures check the matched operation's mounted success schema; real forwarding and privacy remain downstream integration proof
- **AND** static shape checks cannot prove privacy; Orders owns public projection and authenticated integration verifies existing private-field exclusions without closing additive public schemas

### Requirement: Non-production catalogue preserves version and active trust

The non-production catalogue SHALL allow authorized staff to choose configured service versions independently. It SHALL be unavailable publicly, forbid external resolution during validation and rendering, and bind fetched documents to the active trust generation.

#### Scenario: Staff selects a configured version, without public access

- **WHEN** authorized staff select a configured service and version in a non-production environment
- **THEN** only that configured document is returned and no external content is resolved during validation or rendering
- **WHEN** a public caller requests the catalogue
- **THEN** the catalogue is unavailable to that caller

#### Scenario: Trust rotates during a refresh

- **WHEN** trust rotates while an earlier document fetch is in progress
- **THEN** a result from retired trust cannot populate, replace, or revalidate the active binding, and subsequent fetches use the active trust policy

### Requirement: Private v2 service routing is compatible with published clients

Private v2 routing SHALL remain limited to the required service workloads. Published v1 IDL and public wire SHALL remain unchanged. Service ownership SHALL enforce paid, approved, and currently verified readiness before granting entitlements.

#### Scenario: Unqualified or unauthorized entitlement request

- **WHEN** a caller is not an allowed private workload or the order lacks payment, approval, or current matching readiness evidence
- **THEN** no entitlement is granted

#### Scenario: Private echoes do not select a different revision

- **WHEN** an authorized private call carries request binding echoes or optional `VerifyLicense` claims echoes
- **THEN** entitlement and current-license lookups require the request generation echo; `VerifyLicense` requires tenant and subscription echoes and can only corroborate optional order and signed-document revision against verified claims
- **AND** inadmissible bindings fail using the existing `invalid_request` mapping

#### Scenario: Positive Licensing results require current Orders authority

- **WHEN** either Licensing RPC is called for a validated binding
- **THEN** it returns a positive result only after Orders confirms through authoritative primary state that the tenant is active, the order belongs to that tenant, the subscription belongs to the validated tenant and order, and the desired entitlement generation is current and eligible
- **AND** a valid signature or matching echo cannot substitute for that current positive Orders result

#### Scenario: Private identity rejection is distinct from an authorized scoped miss

- **WHEN** a caller has the wrong identity or lacks the operation permission
- **THEN** the request is rejected before tenant, order, subscription or grant data is read, and no state changes
- **WHEN** a caller is authenticated and authorized and a well-formed binding is not owned or visible within scope
- **THEN** the authoritative scoped lookup may be needed to decide the miss, which remains `NOT_FOUND` with `not_found`
- **AND** no cross-scope existence is revealed and no state changes

#### Scenario: Durable events arrive late, reordered or duplicated

- **WHEN** an already processed or superseded desired-state or licence-state event is replayed, including after restart
- **THEN** the same order and tenant state is retained without an extra grant or stale activation
