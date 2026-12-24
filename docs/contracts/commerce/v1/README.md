# Commerce gateway contract v1

This directory is the normative, versioned source of truth for the commerce
customer gateway, the commerce admin gateway, the internal Orders and Licensing
gRPC contracts, and the durable `commerce.license-desired.v1` and
`commerce.license-state.v1` RabbitMQ events. `customer.openapi.yaml` and
`admin.openapi.yaml` are OpenAPI 3.1; `orders.proto` and `licensing.proto` are
protobuf; the two event JSON Schemas are draft 2020-12. Executable fixtures are
checked by `tools/commerce-contract.test.mjs`; the frozen error wire map and the
paging reread example are checked by `tools/commerce-wire.test.mjs`.

For the service implementation follow the [service layout](../../../service-structure.md#layout).
Problem examples illustrate the shape. Match errors by HTTP status and stable
`code`. The runtime uses framework problem type URIs, which can be shared by
multiple errors with the same status. The existing draft
`docs/contracts/dedicated-postgresql/v1/openapi.yaml` and its
`/v1/dedicated-database` routes are preserved unchanged; the `/v1/commerce`
flow neither implements nor depends on them. Implementation PRs consume these
checked-in schemas and fixtures instead of keeping a second browser model or a
hand-maintained protocol copy.

## Edge and service addendum

The two-realm edge, authenticated proxy, private service cutover, transport and
API catalogue rules are normative in
[edge-and-service-http.md](edge-and-service-http.md); the route, document, token
and transport topology is machine-checked in
[edge-topology.json](edge-topology.json). The public v1 wire in this directory is
unchanged by that addendum. [../internal/v2/orders.proto](../internal/v2/orders.proto)
and [../internal/v2/licensing.proto](../internal/v2/licensing.proto) are the
private cutover for the three retained RPCs; the v1 protos remain historical
compatible source.

## Authority and the three gates

- **Payment: Stripe Billing is the authority.** The payment fact comes from a
  signed event-triggered provider re-fetch that binds the order, recurring
  price, currency, amount and current paid period. Notification arrival order
  never establishes state, and a failed re-fetch never extends the verified
  paid window. A refund, cancellation or dispute confirmed by the provider
  disables entitlement; it never deletes data.
- **Approval is a separate, auditable and final staff decision.** It records the
  authenticated staff actor, the trimmed reason, the server UTC time and the
  order ID. The first decision is final.
- **Readiness comes from a current allowlisted placement plus a read-only
  tenant/order/subscription/placement marker check.** The Admin evidence
  reference is an audit string, not proof, and is never fetched. Shared remains
  tenant isolated; a dedicated target is a tenant-specific database, not a
  cluster; optional replica access additionally requires a read-only standby
  with the same binding.

Effective entitlement requires paid **and** approved **and** a matching
nonstale readiness proof. A higher monotonic desired generation supersedes prior
facts. `CustomerOrder` carries this generation internally as optional protobuf
`desired_revision = 11`, positive only when its status is `active`; it is neither
the order revision nor the signed-license revision and is never serialized on
customer or Admin HTTP. For all three customer entry points, the Orders HTTP
host uses validated delegated tenant context and the same Orders snapshot
binding of order, subscription and desired generation to retrieve the current
license; the public edge performs no license lookup. Orders publishes desired
state through its outbox; Licensing answers with
a versioned event that Orders applies through a durable inbox. License expiry is
clamped to `min(paidPeriodEnd, probeObservedAt + 15 minutes)`. The customer UI
distinguishes pending payment, pending approval, pending readiness, active,
rejected and failed.

## State and permission matrix

Customer status is derived; it is never supplied by a client.

| `status`           | Paid | Approved | Current proof                   | `license` on customer order |
| ------------------ | ---- | -------- | ------------------------------- | --------------------------- |
| `pendingPayment`   | no   | —        | —                               | `null`                      |
| `pendingApproval`  | yes  | pending  | —                               | `null`                      |
| `pendingReadiness` | yes  | approved | missing/stale/retrying proof    | `null`                      |
| `pendingReadiness` | yes  | approved | fresh proof; grant not observed | `null`                      |
| `active`           | yes  | approved | current                         | signed envelope             |
| `rejected`         | —    | rejected | —                               | `null`                      |
| `failed`           | yes  | approved | terminal failure                | `null`                      |

`failed` is a paid and approved order with a current terminal placement failure.
Retryable `probe_unavailable` is never terminal: it remains Admin `verifying` and
customer `pendingReadiness` with no license.

`active` is the only status that exposes the signed document, and only for the
caller's own tenant and subject. An order outside that scope returns the same
`404 not_found` shape as an absent order.

For an active Orders snapshot the Orders HTTP host owns the customer license
projection and obtains the license for that exact desired generation through
its private Licensing workload identity; the public edge holds no Licensing
credential and performs no license lookup. If the grant is absent, revoked or
mismatched (including Licensing `NOT_FOUND`), only the initial license lookup
(`phase: initial`) permits exactly one `GetCustomerOrder` reread of that order
using the original authenticated tenant and subject; Licensing `NOT_FOUND` is
never emitted as an HTTP 404 by itself. If that reread finds the order gone or
now outside scope, fail the whole request with the existing scoped `404
not_found`; if it is still in scope but now nonactive, return its latest
projection with `license:null`; if still active, confirm that reread generation
once with the `confirmation` license lookup. That internal workload confirmation
is governed by `licensingConfirmation`: every non-OK `GetCurrentLicense` result,
including a well-formed `PERMISSION_DENIED` with the `forbidden` trailer,
fails closed before the ordinary code table or the initial-only exception. A
clean OK is not an error, but the Orders HTTP host must still confirm the exact
tenant, order, subscription and
desired generation grant; a malformed OK stays fail-closed. The same
whole-response outcome applies to a confirmation-phase miss, a still-unconfirmed
active generation, an absent/zero active generation, or Orders or Licensing
being transport/store unavailable: the entire detail, list or checkout response
is `503 dependency_unavailable`, with no second reread, retry, cursor, partial
result, cached license or invented status. Ordinary caller authorization denials
keep `403 forbidden`, and an Orders `NOT_FOUND` keeps the scoped `404 not_found`;
they are not internal workload confirmation
failures. Nonactive snapshots never call Licensing. Checkout replay first finds
the receipt scoped to tenant, subject and idempotency key, then compares the
original basket revision before current basket validation; it
preserves the bound order and uses `checkoutUrl:null` when non-payable.

Customer page membership is fixed by the original scoped Orders page. That page
also supplies the opaque `nextCursor`, a string or `null` including `null` on
the final page, and the gateway returns that exact value; the cursor is never
recomputed from replacements or client input. The per-order license-confirmation
reread may replace only the projection of that same order, and only within the
same validated tenant and subject scope. A reread never adds, removes, promotes
or backfills an order, so there is no refill and page boundaries never move.
After replacements, emit the customer page sorted by `updatedAt` descending,
then `orderId` ascending as the deterministic tie-breaker. Admin pages use the
same sort without license rereads. The scoped whole-request `404 not_found`
and `503 dependency_unavailable` behavior above is unchanged; a partial page
is never returned.

| Surface                             | Required permission                                  | Enforced                                                                                          |
| ----------------------------------- | ---------------------------------------------------- | ------------------------------------------------------------------------------------------------- |
| Customer catalog, basket and orders | `commerce.customer` on the customer gateway audience | Gateway validates the token and delegates; Orders independently enforces tenant and subject scope |
| Admin order list and detail         | `CommerceOrdersRead`                                 | Gateway admits by named role; Orders independently enforces the route role and tenant scope       |
| Admin approve/reject decision       | `CommerceOrdersDecide`                               | Gateway admits by named role; Orders independently enforces the route role and tenant scope       |
| Admin placement evidence            | `CommercePlacementRecord`                            | Gateway admits by named role; Orders independently enforces the route role and tenant scope       |

All six customer operations declare `403 forbidden`; operations with a path or
body also declare `400 invalid_request`, including a malformed `orderId` UUID.
An authenticated customer principal without `commerce.customer` receives
`403 forbidden`.

Each Admin policy binds the same-named staff role on the Admin audience. The
Admin gateway authenticates the staff principal and checks the named route
role for admission before delegation; it does not resolve or authorize the
tenant. Orders independently checks the same route role before resolving and
authorizing the URL tenant. Each request selects exactly one tenant; there is
no unrestricted global query. Reading an order does not grant decision or
evidence permission. No provisioning, deletion, manual mark-paid, force-ready
or readiness-override operation exists in either contract.

## Wire conventions

- JSON UUID strings for order, subscription, tenant, placement and message
  identifiers. `tenantId` is the immutable Keycloak organization UUID; no second
  tenant registry exists and the browser never supplies tenant authority.
  `actorId` is the authenticated subject string; `keyId` is an opaque rotation
  identifier; offer, price, add-on and provider identifiers are opaque strings.
- Timestamps are RFC 3339 UTC with a `Z` suffix. Enums are strings. Money uses
  positive integer minor units bounded by JavaScript's safe-integer limit
  (9007199254740991) and uppercase ISO 4217 currency. Order, decision and
  license revisions are bounded `uint32` integers starting at 1; a basket
  starts at revision 0 and increments on create, update and clear without
  resetting when the selection is emptied.
- Responses distinguish `null` from absent explicitly. Nullable values are
  present as `null` until populated; consumers must not infer meaning from an
  omitted field.
- v1 is additive only. Consumers ignore unknown response properties and safely
  render unknown string enum values. Requests reject unknown properties.
- `shared` and `dedicated` are the only tiers; `dedicated` means a
  tenant-specific database, not a cluster.

## Basket and checkout semantics

One basket exists per authenticated tenant and subject. An untouched basket is
`{selection: null, revision: 0, total: null}`. `PUT /v1/commerce/basket` takes
the last observed `expectedRevision`; `0` is valid only to create the first
selection. The server canonicalizes the selection (sorted, deduplicated add-on
codes), recomputes `total` from catalog prices, and rejects codes that are not
currently offered with `422 unsupported_option`. Duplicate add-on codes are
`400 invalid_request`. Price and selection snapshots are server-owned; browser
data never determines the price mapping.

`POST /v1/commerce/orders` requires an `Idempotency-Key` UUID and the current
`basketRevision`. The first create and every successful replay of the same
intent return HTTP 201 with the same `orderId`. On replay, the Orders receipt is
checked before current basket state; retry with the original `{basketRevision}`
and key even after basket clear or change. The replay projects the order's
current lifecycle status and includes `checkoutUrl: null` when no longer payable. A replay with a different
`basketRevision` is `409 idempotency_conflict`. A new key against an
already-consumed revision is `409 stale_revision`; an empty basket is
`409 invalid_transition`. The immutable selection and price snapshot, order and
subscription IDs, and the intent receipt are stored in one transaction before
the basket is cleared in that same transaction. An order can exist while
checkout is unavailable after a retryable provider failure; the intent stays
bound to it and `checkoutUrl` is `null`. Replays return the current
`checkoutUrl` while the order is still payable, otherwise `null`. A
`checkoutUrl`, when present, is an `https://` URL on the exact configured
provider checkout origin.

## Final decision and evidence semantics

`POST .../decision` accepts `{decision, reason, expectedRevision}` with a
trimmed nonblank reason of at most 512 characters. With a matching revision,
`pending → approved` or `pending → rejected`; every later decision attempt is
`409 invalid_transition`, because the first decision is final. The actor comes
from the authenticated staff principal, never from the request body.

`POST .../placement-evidence` accepts `{placementId, evidenceReference,
expectedRevision}`. Evidence can be recorded or re-recorded only while the
order is approved and currently paid. `evidenceReference` is a bounded nonsecret
audit string of at most 512 characters. Newest evidence receives a fresh
revision even for the same placement, and a result for an older evidence
revision never overwrites it. Verification is asynchronous and internal; the
operation returns the updated Admin order, never a staff- or browser-supplied
`ready` flag. `probe_unavailable` is retryable and nonterminal: Admin remains
`fulfillment.status: "verifying"` with `failureCode: "probe_unavailable"`, and
the customer remains `pendingReadiness` with no license. `binding_mismatch` and
`capability_unavailable` are terminal fulfillment failures.

Admin order shapes add `payment`, `approval`, `fulfillment` and `audit` to the
customer metadata and omit the `license` document, provider references and
secret identifiers. `audit[].action` is `approve`, `reject` or
`recordPlacementEvidence`.

The Admin status matrix uses the same lifecycle precedence as the customer
projection. A `failed` status is paid and approved with a current terminal
fulfillment failure; only `binding_mismatch` and `capability_unavailable` are
terminal. `probe_unavailable` remains `verifying` and is retried. `active`
requires a current paid period, approved decision, fresh ready proof, and a
matching active grant for the current desired generation.

## Internal gRPC contract (historical v1 compatible source)

This section documents the frozen v1 message shapes; it is not a live dispatch.
No live v1 gRPC host exists. The runtime private contract is v2 with exactly
three RPCs — `Orders/CheckCurrentEntitlement`, `Licensing/GetCurrentLicense` and
`Licensing/VerifyLicense` — defined in
[../internal/v2/orders.proto](../internal/v2/orders.proto) and
[../internal/v2/licensing.proto](../internal/v2/licensing.proto).

In the historical v1 mapping, HTTP messages map to Orders RPCs rather than a
second state model: `GetCatalog`,
`GetBasket`, `PutBasket`, `CreateOrder`, `ListCustomerOrders`,
`GetCustomerOrder`, `ListAdminOrders`, `GetAdminOrder`, `DecideOrder`,
`RecordPlacementEvidence`, and the internal `CheckCurrentEntitlement`. Licensing
exposes `GetCurrentLicense` and `VerifyLicense`.

- Delegated identity and tenant context travel in established call metadata, not
  as trusted request fields. The handler verifies metadata matches the requested
  binding. A customer middleware path cannot reach staff RPCs.
- For both Admin mutations, the gateway validates the route's `{orderId}` UUID
  and copies it into `DecideOrderRequest.order_id` or
  `RecordPlacementEvidenceRequest.order_id` (tag 4 in each). The HTTP bodies do
  not carry the target, tenant, or actor. Orders resolves the target by the
  verified delegated tenant and the request's `order_id` before checking its
  revision. A missing or out-of-scope order returns scoped `404 not_found`;
  a matching revision never substitutes for the target or grants access.
- `CheckCurrentEntitlement` takes `{tenantId, orderId, subscriptionId,
  desiredRevision}` and answers `{eligible}` from Orders' own durable facts. It
  is callable only by the scoped Licensing workload, and the v2
  `CheckCurrentEntitlement` path keeps no synchronous down-call to Licensing.
  The separate customer license projection is the exception: it is Orders →
  Licensing, as fixed by the addendum (sections 5.7 and 7).
- `GetCurrentLicense` takes the same binding and returns the customer license
  envelope, or `NOT_FOUND` when no active grant matches the desired generation.
- `VerifyLicense` is an authorized workload API, not an edge endpoint. It takes
  the document plus expected tenant and subscription and returns effective
  claims, or a stable rejection: `invalid_signature`, `expired`, `revoked`,
  `wrong_binding` or `unknown_key`.
- Protobuf uses field numbers in the listed schema order starting at 1,
  message presence or `optional` for nullable JSON values,
  `google.protobuf.Timestamp` for UTC instants, and `UNSPECIFIED = 0` for every
  enum. Removed fields reserve their number and name.

## Durable events

`commerce.license-desired.v1` (Orders → Licensing) and
`commerce.license-state.v1` (Licensing → Orders) share
`{messageId, occurredAt, tenantId, orderId, subscriptionId, revision}`. Desired
state adds `{enabled, tier, addOnCodes, notAfter}`; the grant outcome adds
`{desiredRevision, state, licenseRevision, keyId, expiresAt}`, where the active
values are `null` when `state` is `inactive`.

`revision` is the desired entitlement generation the message is about; for the
state event it must equal `desiredRevision`. The desired revision is a durable,
monotonically increasing Orders generation for effective-entitlement changes.
Licensing ignores lower or equal generations, processes full desired snapshots
and returns the effective revision. Orders accepts only an outcome whose
`desiredRevision` matches its current desired generation. `messageId` stays
stable across transport retries; consumers deduplicate on it. Broker payloads
contain no license document, credentials or private key. Publishing uses the
transactional outbox and consumption uses a durable inbox; arrival order does
not establish state.

## License document semantics

Licensing issues `Standard.Licensing` signed documents binding the tenant,
order, subscription, effective tier and allowed add-ons, expiry, revision and
key ID. A document never embeds endpoints, hosts, credentials or connection
strings. The active signer is supplied through injected managed secret
configuration; only its public verification keys are distributed. Verification
validates the signature, tenant/subscription binding, revision, current
entitlement state and expiry.

Expiry is clamped to the paid period end and to the readiness proof freshness,
so a missed refresh cannot leave a license valid past its evidence. When
entitlement is disabled or superseded, verification returns `revoked`. Key
rotation preserves public-key semantics: a license remains verifiable while its
`keyId` is trusted and unexpired; after the old public key is removed,
verification returns `unknown_key`. A replayed older revision, a tampered
document, a wrong tenant/subscription binding and an expired document each map
to their stable rejection code. `GetCurrentLicense` fails closed: if it cannot
confirm current Orders entitlement, it returns unavailable rather than accepting
an unverifiable license.

## Errors

Errors use `application/problem+json` with a stable `code` plus `type`, `title`,
`status`, and `detail` only when sanitized. Details never contain secrets,
provider exception text, raw SQL errors or placement connection data.

Each stable HTTP code is frozen to exactly one gRPC status/code pair:

| HTTP | `code`                   | gRPC status | gRPC code             | Meaning                                          |
| ---- | ------------------------ | ----------- | --------------------- | ------------------------------------------------ |
| 400  | `invalid_request`        | 3           | `INVALID_ARGUMENT`    | Schema or semantic validation failure            |
| 401  | `unauthenticated`        | 16          | `UNAUTHENTICATED`     | Missing or invalid credentials                   |
| 403  | `forbidden`              | 7           | `PERMISSION_DENIED`   | Authenticated but not permitted                  |
| 404  | `not_found`              | 5           | `NOT_FOUND`           | Absent or another tenant's resource              |
| 409  | `idempotency_conflict`   | 6           | `ALREADY_EXISTS`      | Same key, changed intent                         |
| 409  | `stale_revision`         | 10          | `ABORTED`             | Optimistic concurrency failure                   |
| 409  | `invalid_transition`     | 9           | `FAILED_PRECONDITION` | Illegal domain transition                        |
| 422  | `unsupported_option`     | 9           | `FAILED_PRECONDITION` | Offer or add-on not currently offered            |
| 503  | `dependency_unavailable` | 14          | `UNAVAILABLE`         | Retryable dependency failure; retry with backoff |

This table is the normative wire map; `customer.openapi.yaml` mirrors it as the
document-level `x-commerce-error-wire` extension and
`tools/commerce-wire.test.mjs` executes it. The public edge validates an Orders
HTTP dependency response at the HTTP level against the matched public
operation, using the response status and the Problem `code`. A non-OK Orders
response is valid only when its media type is `application/problem+json`, its
HTTP status is declared by the matched operation in the frozen OpenAPI, its
`code` is in that operation's allowed code set for that status (the
per-operation error allowlist in
[edge-and-service-http.md](edge-and-service-http.md#62-layer-behavior)), and
that `code` maps to exactly that status. A status/code pair that is globally
valid but not allowed for the matched operation is malformed and fails closed
exactly like any other malformed dependency response. The three `409` codes
stay distinct: `idempotency_conflict`, `stale_revision` and
`invalid_transition` are never collapsed or crossed, and every valid scoped
`404`, `409` and `422` that the matched operation admits passes through
unchanged; the edge never converts one of them to `503`. An Orders HTTP
dependency response is malformed when the media type is not
`application/problem+json`, when the status is not declared by the
matched operation, when the `code` is missing, unknown or not in the matched
operation's allowed code set for that status, when the `code` does not map to
the observed status, when the Problem body is otherwise malformed, or when a
success response carries a Problem. Malformed responses fail closed as
`503 dependency_unavailable`, never as a guessed 4xx, and the edge never
forwards a dependency's message text, details or status string.

The `teck-commerce-error-code` trailer is a private gRPC contract, not part of
the edge → Orders HTTP hop. Its exact lowercase ASCII value and its frozen
gRPC status/code pair are validated only by the calling workload on private
RPCs: Orders validating Licensing (`GetCurrentLicense`, `VerifyLicense`) and
Licensing validating Orders (`CheckCurrentEntitlement`). The edge does not read
trailers on the HTTP hop. Licensing trailer interpretation, the
`licensingConfirmation` phase rules and the initial-only reread are enforced by
the Orders HTTP host, not the public edge; the edge holds no Licensing
credential and makes no Licensing call.

One call class takes precedence over the generic map. The `confirmation`
`GetCurrentLicense` lookup is the internal workload confirmation performed by
the Orders HTTP host after a still-active Orders reread. The extension declares
its sibling
`licensingConfirmation` mapping as `operation: GetCurrentLicense`, `phase:
confirmation`, `when: unsuccessful`, `action: fail-closed`, evaluated ahead of
the ordinary `codes` table and the initial-only `licensingNotFound` exception.
Every non-OK result of that call, including a well-formed `PERMISSION_DENIED`
with the `forbidden` trailer, fails closed to whole-response `503
dependency_unavailable`. The Orders HTTP host does not reread Orders again or
retry, and no cursor or partial result is emitted. A clean OK is not an error,
but the Orders HTTP host must still confirm the exact tenant, order,
subscription and desired generation grant; a malformed OK, such as one carrying
an error trailer, remains
fail-closed. This is an internal workload failure, distinct from caller
authorization: ordinary edge or Orders denials keep `403 forbidden`, and an
Orders `NOT_FOUND` keeps the scoped `404 not_found`.

Licensing `NOT_FOUND` on `GetCurrentLicense` is the one deliberate exception to
the ordinary code table, and only for the `initial` phase. It is resolved by
call phase rather than by the ordinary table and is never emitted as an HTTP
error by itself; the extension records `phase: initial` with `action:
reread-order-once` and `otherwise: fail-closed`. Only a valid `GetCurrentLicense`
`NOT_FOUND` in the `initial` phase gets the reread action: exactly one Orders
`GetCustomerOrder` reread of the same order within the original authenticated
tenant and subject scope described above. Only that reread outcome decides
between the scoped `404 not_found`, the latest nonactive projection, and the
confirmation lookup. The `initial` exception never applies to `confirmation`:
that phase is governed by `licensingConfirmation` above. Any other phase and a
missing phase resolve as `otherwise: fail-closed` to the whole-response `503
dependency_unavailable`, with no further reread or retry and no partial result;
they never fall through to the ordinary scoped `404 not_found`. Retryable
dependency failures never advance state. `503` may carry an integer
`Retry-After`.

## Compatibility and versioning

Within v1, add optional response properties, endpoints, optional query
parameters and new stable error codes while preserving existing behavior. Do not
add required request properties, remove or rename properties, change
types/nullability or status semantics, repurpose a field, or remove an error
code. Changing a stable code's HTTP status, its frozen gRPC status/code pair or
the `teck-commerce-error-code` trailer key is also breaking. Breaking semantics
require `.v2` routes/events and new protobuf packages
(`teck.cloud.commerce.orders.v2`, `teck.cloud.commerce.licensing.v2`), with a
migration and dual-version plan. Never silently rewrite a published v1 file.
Expanding required response properties is also breaking for clients that
validate closed response schemas.

## Verification and fixtures

`bun run test:tooling` runs `tools/commerce-contract.test.mjs`, which executes
`tools/verify-commerce-contract.mjs` and rejects mutations of the checked-in
contract. It validates both OpenAPI documents, every JSON example, the two event
schemas, the protobuf structure and the license verification matrix, then compiles
both protos:

```bash
dotnet build docs/contracts/commerce/v1/Commerce.Contract.Protos.csproj -p:RestoreLockedMode=true
```

`bun run test:tooling` also runs `tools/commerce-wire.test.mjs`, which reads the
`x-commerce-error-wire` and `x-commerce-paging-example` extensions from
`customer.openapi.yaml`, compares the error map with this README's table,
executes the phase-aware fail-closed resolver for every error class, including
the pairs that share an HTTP status and the `initial`-versus-`confirmation`
Licensing `NOT_FOUND` split, and replays the paging example to prove fixed
membership, the B-then-A reorder and the unchanged original cursor.

`Commerce.Contract.Protos.csproj` references the central `Grpc.Tools` and
`Google.Protobuf` versions, compiles `orders.proto` and `licensing.proto` with
`GrpcServices="None"` (messages only, no server or client generation), and is
not registered as a runtime service or as an Nx project.

Fixture prices `1000` and `3000` USD monthly, plus `500` for
`replicaReadAccess`, are isolated test values, not production prices. The
license `document` strings in the fixtures are placeholders, not verifiable
signatures.

## Provider and consumer approval record

Provider sign-off (Orders, Licensing, customer gateway, admin gateway) and
consumer sign-off (Storefront, Admin) are recorded in the PR conversation,
Teck.Cloud #26 and Multica TECCL-11 against the exact PR head SHA. Editing this
file to record a sign-off would move the revision it approves, so the
conversation is authoritative. Until the named owners record approval against
the same revision, these files are a review draft, not an approved
implementation contract.
