# Commerce edge and service HTTP contract v1

Status: normative v1 addendum. This document extends [README.md](../../README.md)
without changing the public v1 wire. It is contract-only: it defines required
edge, identity, transport and catalogue behavior. It adds no application,
runtime, persistence, Aspire, deployment or GitOps change and no rollout plan.

The machine-checked enumerations are in [edge-topology.json](edge-topology.json).
Where this document names a route, document, token profile, transport profile or
catalogue value, that JSON is the authoritative copy and any divergence is a
contract defect. The private messages are in
[../../grpc/v2/orders.proto](../../grpc/v2/orders.proto) and
[../../grpc/v2/licensing.proto](../../grpc/v2/licensing.proto); the public
documents are [customer.openapi.yaml](customer.openapi.yaml) and
[admin.openapi.yaml](admin.openapi.yaml).

In this document "must" and "must not" are binding requirements. A requirement
that cannot be satisfied must fail closed; it must not be weakened to keep a
request flowing.

## 1. Scope and authority

### 1.1 Frozen public v1 wire

Except for the narrow product-family exception in section 1.1.1, this addendum
changes none of the following:

- any public v1 path, verb or `operationId`;
- any public v1 HTTP status or media type, including `application/json` and
  `application/problem+json`;
- any public v1 request or response field, its type, nullability, enum spelling,
  ordering rule or example;
- any cursor, idempotency-key, expected-revision or license-revision rule;
- the signed license envelope or the customer/admin license projection rules;
- any frozen v1 Problem code, its HTTP status, its gRPC status/code pair or the
  `teck-commerce-error-code` trailer key;
- either `commerce.license-desired.v1` or `commerce.license-state.v1`, including
  its exchange, routing, message identity, schema, examples, fixtures or
  baseline JSON wire shape.

Except for the fields, examples and staff catalog operation permitted in section 1.1.1,
the only permitted edits to the two OpenAPI documents for this addendum are
documentation prose in `info.description`, in
`components.securitySchemes.bearerAuth.description`, in the
`createCommerceOrder`, `getCommerceOrder`, `decideAdminCommerceOrder` and
`recordAdminPlacementEvidence` operation `description` fields,
and in the documentation `description` fields inside the
`x-commerce-error-wire` extension. Every structural element remains frozen:
paths, verbs, `operationId`s, `x-required-permission`, parameters, responses,
media types, schemas, examples and every wire-bearing value of the extension
(`operation`, `phase`, `when`, `action` and the status/code pairs).

#### 1.1.1 Product-family contract exception (PF-1 and PF-2)

The approved product-family identity change (Teck.Cloud #153, OpenSpec
`commerce-product-family-identity`) makes one narrow exception to the structural
freeze above. Only the following additions and their matching fixtures are
permitted:

- optional `productFamilyId` response properties on the customer catalog
  `Offer` and nested `AddOn`, and optional `productFamilyId` and original
  `offerId` response properties on `CustomerOrder` and `AdminOrder`, with the
  corresponding compatible example values in
  [customer.openapi.yaml](customer.openapi.yaml),
  [admin.openapi.yaml](admin.openapi.yaml) and
  [../../examples/v1/](../../examples/v1/). No existing field is removed,
  renamed, retyped or made required, and no request schema accepts
  `productFamilyId` or a top-level order `offerId`. `productFamilyId` is an
  opaque string matching `^[a-z][a-z0-9-]{0,63}$`, not an enum; a historical
  order without proven family omits it rather than returning `null`.
- the active staff catalog operation
  `GET /v1/admin/commerce/tenants/{tenantId}/catalog`, operation
  `getAdminCommerceCatalog`, in [admin.openapi.yaml](admin.openapi.yaml) and
  [edge-topology.json](edge-topology.json). It requires
  `CommerceOrdersRead`, returns `200 { "offers": [...] }` with
  `productFamilyId` required on each offered `Offer` and nested `AddOn`, and
  declares errors `400 invalid_request`, `401 unauthenticated`,
  `403 forbidden` and `503 dependency_unavailable`. Its staff API documentation
  scope is loopback only and is never exposed on the customer or public partner
  catalogue. The operation has no request body, write behavior, 404 or
  cross-tenant query, is backed by the live Orders implementation and generated
  Admin client, and accepts no new grant, audience or customer token.

The staff catalog operation is the only active Admin catalog route beyond the
orders list, detail, decision and placement-evidence operations. It is included
in the eleven public operations and five live Admin operations, the route table,
permission and Problem inventories, edge topology, loopback documentation and
generated Admin client; the customer surface has no `getAdminCommerceCatalog`
operation. The former staged `proposed-admin-catalog.openapi.yaml` amendment is
removed. All other structural and wire requirements in this section remain
frozen.

### 1.2 Normative sources and precedence

The normative sources are disjoint:

| Source                                                                                                                      | Governs                                                                                                                                                          |
| --------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| [README.md](../../README.md) and the two OpenAPI documents                                                                  | Public v1 HTTP message shapes, statuses, Problem codes, cursors, revisions, idempotency and license envelope                                                     |
| [../../grpc/v2/orders.proto](../../grpc/v2/orders.proto) and [../../grpc/v2/licensing.proto](../../grpc/v2/licensing.proto) | Private v2 gRPC packages, messages, field numbers, presence and retained RPC set                                                                                 |
| [edge-topology.json](edge-topology.json)                                                                                    | The enumerated route, document, token-profile, transport-profile and catalogue values                                                                            |
| This document                                                                                                               | Edge process ownership, proxy admission, realm and principal delegation, service enforcement, private workload identity, transport policy and catalogue behavior |

A value repeated in this document and in `edge-topology.json` must agree
exactly. A conflict is not resolved by choosing the more permissive source; it
must stop the change.

### 1.3 Contract-only boundary

This document does not define application behavior, persistence, background
jobs, Aspire composition, deployment, GitOps, RabbitMQ topology configuration,
secrets provisioning or rollout order. The executable behavior that must
follow from it belongs to the implementation and infrastructure changes that
consume this contract.

## 2. Edge ownership and route matrix

### 2.1 Two separate edge processes

Commerce has exactly two public HTTP edge processes:

- `commerce-customer-gateway`, the Customer edge;
- `commerce-admin-gateway`, the Admin edge.

They are separate YARP processes with separate configuration, listeners,
clients, secrets, authentication schemes, health endpoints, deployment units
and failure domains. Neither process hosts the other's routes, and neither
selects the other's cluster. A shared library may supply common proxy mechanics,
but there is no shared public listener and no shared issuer handler.

Both edges point their business traffic at the same Orders HTTP cluster,
`orders-v1`. Orders owns every public operation in the route table. The edges do
not call Licensing, do not call Orders gRPC, and do not implement a second
business state model.

### 2.2 Exact route table

These are the only public routes. Each row is a distinct YARP route whose
`RouteId` equals the OpenAPI `operationId`. The route forwards the same verb,
the exact path and the original query string to `orders-v1`.

| Edge     | Method | Path                                                                        | Operation ID (`RouteId`)           | Cluster ID  |
| -------- | ------ | --------------------------------------------------------------------------- | ---------------------------------- | ----------- |
| customer | `GET`  | `/v1/commerce/catalog`                                                      | `getCommerceCatalog`               | `orders-v1` |
| customer | `GET`  | `/v1/commerce/basket`                                                       | `getCommerceBasket`                | `orders-v1` |
| customer | `PUT`  | `/v1/commerce/basket`                                                       | `putCommerceBasket`                | `orders-v1` |
| customer | `GET`  | `/v1/commerce/orders`                                                       | `listCommerceOrders`               | `orders-v1` |
| customer | `POST` | `/v1/commerce/orders`                                                       | `createCommerceOrder`              | `orders-v1` |
| customer | `GET`  | `/v1/commerce/orders/{orderId}`                                             | `getCommerceOrder`                 | `orders-v1` |
| admin    | `GET`  | `/v1/admin/commerce/tenants/{tenantId}/orders`                              | `listAdminCommerceOrders`          | `orders-v1` |
| admin    | `GET`  | `/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}`                    | `getAdminCommerceOrder`            | `orders-v1` |
| admin    | `POST` | `/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision`           | `decideAdminCommerceOrder`         | `orders-v1` |
| admin    | `POST` | `/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence` | `recordAdminPlacementEvidence`     | `orders-v1` |
| admin    | `GET`  | `/v1/admin/commerce/tenants/{tenantId}/catalog`                             | `getAdminCommerceCatalog`          | `orders-v1` |
| admin    | `GET`  | `/v1/admin/commerce/organizations`                                          | `searchAdminCommerceOrganizations` | `orders-v1` |
| admin    | `GET`  | `/v1/admin/commerce/order-lookup/{orderId}`                                 | `resolveAdminCommerceOrder`        | `orders-v1` |
| admin    | `GET`  | `/v1/admin/commerce/tenants/{tenantId}/workspace`                           | `getAdminCommerceWorkspace`        | `orders-v1` |
| admin    | `GET`  | `/v1/admin/commerce/order-work-queue`                                       | `listAdminCommerceOrderWorkQueue`  | `orders-v1` |

The Customer edge owns exactly the six customer rows. The Admin edge owns
exactly the nine admin rows. The union is the complete operation set of both
OpenAPI documents; every operation is mapped exactly once, and no route exists
outside this table.

The route's required permission or role is not encoded in the topology table; it
is fixed by the OpenAPI `x-required-permission` extension:

| Routes                                                      | Required authorization                                               |
| ----------------------------------------------------------- | -------------------------------------------------------------------- |
| All customer routes                                         | `commerce.customer` permission on the customer-realm delegated token |
| Admin list, detail, catalog, workspace and discovery routes | `CommerceOrdersRead`                                                 |
| Admin decision route                                        | `CommerceOrdersDecide`                                               |
| Admin placement-evidence route                              | `CommercePlacementRecord`                                            |

### 2.3 Route admission rules

- A route matches only the exact method and exact path above. There is no
  trailing-slash alias, case-variant alias, optional segment, wildcard segment
  and no additional path segment accepted.
- The route `RouteId` must equal the OpenAPI `operationId` exactly. Metrics,
  logs, traces and tests use that identity; no second route name may exist.
- The cluster is fixed by trusted route configuration. No request header, query
  parameter, cookie, body property or claim may select a cluster, destination,
  issuer handler or audience.
- The edge forwards the same HTTP verb. It forwards the raw allowed path, the
  original query string (`limit` and `cursor` included) and the raw request body
  unchanged. It does not reorder, add, remove or reinterpret query parameters.
- There is no catch-all route, no path rewrite that changes the public path, no
  response status translation for successful responses, no body aggregation and
  no synthetic business response.
- There is no audience crossover: a customer route cannot be configured for the
  admin cluster contract, and an admin route cannot accept a customer-realm
  credential. The realm and `azp` checks in section 4 make a crossover fail even
  if route configuration is wrong.
- There is no public proxy route to Orders or Licensing gRPC, to the Stripe
  webhook ingress, to service management or admin endpoints, or to any
  provisioning, deletion or readiness-override operation. Neither edge proxies a service's raw
  document, management surface, reflection or service-to-service endpoint.
  Section 9 describes the gateway's own route-filtered documentation.
- These fifteen v1 routes each proxy a single Orders operation. Orders owns the
  customer license lookup and confirmation in section 5.7. A new gateway
  operation that combines multiple services needs its own FastEndpoints route,
  authorization, response contract and tests outside this proxy table.

### 2.4 Private RPC set

The only private gRPC methods registered or callable in this contract are:

- Orders `teck.cloud.commerce.orders.v2.Orders/CheckCurrentEntitlement`;
- Licensing `teck.cloud.commerce.licensing.v2.Licensing/GetCurrentLicense`;
- Licensing `teck.cloud.commerce.licensing.v2.Licensing/VerifyLicense`.

No public edge route reaches these methods, and no other private RPC exists in
v2. The v1 RPC set, including the customer/admin HTTP-message RPCs, is
historical source only, as described in section 3.

## 3. Private cutover

### 3.1 Historical v1 source, one v2 runtime

The v1 documents [orders.proto](../../grpc/v1/orders.proto) and [licensing.proto](../../grpc/v1/licensing.proto)
remain checked in and compile unchanged. They are historical compatible source,
not a second runtime. There is no v1 gRPC host, no v1 listener, no v1 service
registration, no v1 reflection entry and no dual-version call path.

The runtime private contract is v2 only:

| Service   | Package                            | C# namespace                       |
| --------- | ---------------------------------- | ---------------------------------- |
| Orders    | `teck.cloud.commerce.orders.v2`    | `Teck.Cloud.Commerce.Orders.V2`    |
| Licensing | `teck.cloud.commerce.licensing.v2` | `Teck.Cloud.Commerce.Licensing.V2` |

`orders-v1` and `licensing-v1` are HTTP API document identities used by the
catalogue in section 9. They are not gRPC packages and do not imply a v1 gRPC
runtime. The gRPC package version is `v2` in both directions.

### 3.2 Exactly three retained RPCs

| Service   | RPC                       | Request                          | Response                          |
| --------- | ------------------------- | -------------------------------- | --------------------------------- |
| Orders    | `CheckCurrentEntitlement` | `CheckCurrentEntitlementRequest` | `CheckCurrentEntitlementResponse` |
| Licensing | `GetCurrentLicense`       | `GetCurrentLicenseRequest`       | `GetCurrentLicenseResponse`       |
| Licensing | `VerifyLicense`           | `VerifyLicenseRequest`           | `VerifyLicenseResponse`           |

Field numbers, types, presence and nullability are unchanged from the v1
messages with the same names:

- `CheckCurrentEntitlementRequest`: `tenant_id = 1` string, `order_id = 2`
  string, `subscription_id = 3` string, `desired_revision = 4` uint32.
  `CheckCurrentEntitlementResponse`: `eligible = 1` bool.
- `GetCurrentLicenseRequest`: the same four fields with the same numbers and
  types. `GetCurrentLicenseResponse`: `license = 1` `LicenseEnvelope`.
- `VerifyLicenseRequest`: `document = 1` string, `expected_tenant_id = 2`
  string, `expected_subscription_id = 3` string. `VerifyLicenseResponse`:
  `valid = 1` bool, `claims = 2` `LicenseClaims`, `rejection = 3`
  `RejectionCode`.
- Message-valued fields keep message presence. No `optional` keyword is added
  or removed relative to v1. Every enum keeps `UNSPECIFIED = 0` and its existing
  value numbers. `LicenseClaims` is present only when `valid` is true.
  `LicenseEnvelope` and its `expires_at` keep their v1 types.

Every non-OK response carries exactly one lowercase ASCII value in the
`teck-commerce-error-code` trailer. Missing, repeated, non-ASCII, unknown or
mismatched trailer values, and a success response carrying the trailer, are
malformed results and fail closed; they never become a guessed status or a
positive result.

### 3.3 No detail, list or replay desired-generation field

Orders v2 has no detail/list/replay field for the desired entitlement
generation: in Orders v2 the `desired_revision` request binding appears only on
`CheckCurrentEntitlementRequest`. Licensing v2 keeps its existing
`GetCurrentLicenseRequest.desired_revision = 4` customer license binding
unchanged; that field is the Licensing-side request binding and is not an
Orders detail, list or replay projection. The desired generation remains an
in-process Orders application value that Orders reads from its authoritative
primary state. It is not added to an Orders v2 response, not serialized on
public HTTP and not exported to any edge.

### 3.4 Coordinated replacement

All in-repository callers cut over in one coordinated replacement change: the
same change that introduces the v2 servers and clients removes the v1 client
registrations, v1 service registrations, v1 configuration and v1 call sites. A
partial cutover that leaves a v1 caller alive is not a valid intermediate state.

A v1 runtime shim is not permitted. If a live v1 consumer outside this
repository is verified first, the correct action is to stop and require a
separately reviewed migration; a shim must not be added to this cutover.

Storefront and Admin stay on the v1 public HTTP contract. The published
Wolverine events stay on the v1 schemas. No public v2 HTTP route, public v2
document identity, public v2 event or public v2 wire exists in this contract.

## 4. Realms and principals

### 4.1 Exact realm and principal matrix

The two realms are separate trust domains. The issuer is part of every identity
tuple, so the same client ID in both realms is never interchangeable.

| Realm               | Configured issuer            | Web client (`azp` at ingress) | Edge client                 | Ingress audience            | Delegated audience     | Delegated `azp`             | Authorization                                                           |
| ------------------- | ---------------------------- | ----------------------------- | --------------------------- | --------------------------- | ---------------------- | --------------------------- | ----------------------------------------------------------------------- |
| `commerce-customer` | `<commerce-customer-issuer>` | `storefront`                  | `commerce-customer-gateway` | `commerce-customer-gateway` | `commerce-orders-http` | `commerce-customer-gateway` | `commerce.customer` permission                                          |
| `commerce-admin`    | `<commerce-admin-issuer>`    | `admin`                       | `commerce-admin-gateway`    | `commerce-admin-gateway`    | `commerce-orders-http` | `commerce-admin-gateway`    | `CommerceOrdersRead`, `CommerceOrdersDecide`, `CommercePlacementRecord` |

The delegated audience/authorized-party pairs above are exactly the two HTTP
`tokenProfiles` in `edge-topology.json`; the two workload rows in section 7 are
exactly its two gRPC `tokenProfiles`. The only client ID that appears in both
realms is `commerce-orders-http`. It is the same resource identity in both
realms but never the same principal, because the issuer differs. `storefront`,
`admin`, `commerce-customer-gateway` and `commerce-admin-gateway` belong only to
their named realm. The workload clients in section 7 belong only to
`commerce-admin`.

The public flows are exactly:

- `storefront` → `commerce-customer-gateway` → `commerce-orders-http`;
- `admin` → `commerce-admin-gateway` → `commerce-orders-http`.

An identity tuple is `(issuer, realm, audience, authorized party, subject,
organization UUID if any)`. The edge must treat a mismatch in any component as
a different principal, never as a variant of the same principal.

### 4.2 Edge ingress validation

The credential presented to an edge is a realm access token from the web client,
not an ID token, cookie, refresh token or client assertion. The edge must
validate, using only its configured realm handler:

- the exact configured issuer, matching the token `iss` string exactly; the
  realm is fixed by the handler, never selected from a token claim;
- the token signature against the configured realm keys, with only the
  configured asymmetric algorithms accepted; unsigned, symmetric and
  caller-supplied-key tokens are rejected;
- `exp`, `nbf` and a bounded clock skew; an expired or not-yet-valid token is
  invalid;
- `sub` is present and nonblank;
- the exact expected audience of that edge in that realm,
  `commerce-customer-gateway` or `commerce-admin-gateway`; the Orders audience
  `commerce-orders-http` is only the exchange target, never an ingress
  audience;
- the matching web client (`storefront` or `admin`) or its dedicated
  `-scalar` client when gateway documentation is enabled (section 9.3),
- the token is an access token for that realm and client, not an ID token or a
  token for another client.

An absent, malformed, expired, wrong-issuer, wrong-audience or wrong-`azp`
credential is `401 unauthenticated`. No upstream call and no token exchange
occurs for it.

The edge never accepts a bearer included in a query string, body, cookie or
custom header. It never accepts a tenant, actor, role or organization header as
identity.

### 4.3 Web login and server-side bearer

The web clients use confidential authorization-code flow with PKCE (S256) and
one exact registered callback per environment; no wildcard, query or fragment
callback is accepted. The existing Better Auth split and session-bound grants
remain in force for Storefront and Admin: the browser holds an HttpOnly,
session-bound cookie, and only the server-side session obtains and uses the
access token. No access token or refresh token is exposed to browser JavaScript,
placed in a URL or stored in client-readable storage.

Direct access grants, password grants, implicit flow, token exchange initiated
from the browser and client credentials for a web client are not permitted.
Client secrets come from the secret provider; no credential is checked in.

The edge receives `Authorization: Bearer <access-token>` from the server-side
caller only. `Accept` and `Content-Type` are the documented data headers; they
do not carry identity.

### 4.4 Per-request standard token exchange

For every admitted request, the edge performs one native Keycloak standard token
exchange (RFC 8693) against the token endpoint of the same realm:

| Field                  | Customer edge                                                | Admin edge                                 |
| ---------------------- | ------------------------------------------------------------ | ------------------------------------------ |
| `grant_type`           | `urn:ietf:params:oauth:grant-type:token-exchange`            | same                                       |
| `client_id`            | `commerce-customer-gateway`                                  | `commerce-admin-gateway`                   |
| `client_secret`        | configured confidential secret                               | configured confidential secret             |
| `subject_token`        | the validated ingress access token                           | the validated ingress access token         |
| `subject_token_type`   | `urn:ietf:params:oauth:token-type:access_token`              | same                                       |
| `requested_token_type` | `urn:ietf:params:oauth:token-type:access_token`              | same                                       |
| `audience`             | `commerce-orders-http`                                       | `commerce-orders-http`                     |
| `scope`                | `organization:<alias>` for the single validated organization | absent; no organization scope is requested |

The customer edge must use the existing `ExchangeForOrganizationAsync` path with
the alias from the validated native organization claim. It must not construct
the scope from an alias header, cookie or body value. The admin edge uses the
plain exchange path and requests no organization scope, because staff do not
need membership in the target customer organization.

The edge must not:

- request a refresh token or use a refresh grant;
- cache tokens in memory, Redis, fusion cache or any shared store;
- reuse one request's exchanged token for another request;
- exchange across realms or use the other realm's edge client;
- use client credentials as a fallback for a user exchange;
- forward the original ingress bearer upstream.

The token-exchange HTTP client disables automatic redirects. Any redirect
response from the token endpoint is a malformed dependency response: it is
never followed, no credential is re-sent to the redirect location, and the edge
fails closed with the existing sanitized `503 dependency_unavailable`. The
original ingress bearer is never forwarded as a fallback. A valid, authorized
issuer refusing the requested audience or organization scope remains
`403 forbidden` per section 4.5; it is not a dependency failure.

Each request performs its own exchange and uses its own result.

### 4.5 Exchanged token validation and fail-closed preservation

Before forwarding, the edge must validate the exchanged token with the same
realm keys and require:

- the same exact issuer and realm as the ingress token;
- the same `sub` as the ingress token;
- exactly the target audience `commerce-orders-http` and no other protected
  Commerce audience;
- exactly the delegated authorized party, `commerce-customer-gateway` or
  `commerce-admin-gateway`;
- for the customer flow, the same selected organization UUID as the ingress
  token, unchanged;
- a valid, non-expired lifetime.

If the issuer, subject, selected organization UUID, target audience or
authorized party cannot be preserved, or if the exchange result is malformed,
the edge fails closed. It never forwards the original bearer, never retries as a
different client, never falls back to another realm and never returns a cached
or partial business response. A transient identity-provider failure is a
sanitized `503 dependency_unavailable`. A redirect from the token endpoint is a
malformed dependency response, not a transient failure: it is never followed and
maps to the same sanitized `503 dependency_unavailable`. A valid, authorized
identity provider refusing the requested audience or organization scope is
`403 forbidden`.

### 4.6 Issuer binding and metadata

Each edge registers exactly one configured realm handler: the Customer edge has
only the `commerce-customer` handler and the Admin edge has only the
`commerce-admin` handler. An edge never dispatches between realms and never
holds both handlers. The edge reads `iss` only to compare the token against
that single configured issuer. A token whose `iss` is not exactly that value is
rejected with `401 unauthenticated` before any token exchange, and no
metadata or key discovery is consulted for that unknown issuer.

Accepting both delegated HTTP issuers — `CommerceCustomerHttp` for customer
routes and `CommerceAdminHttp` for admin routes — belongs to the Orders HTTP
host, which registers the separate issuer-bound handlers of section 5.1. It is
not an edge behavior, and no edge configuration contains another realm's issuer
or client.

The edge must not:

- query issuer metadata supplied by the token, such as a URL in a claim or a
  token header;
- accept a realm name or issuer chosen by a claim;
- use discovery metadata from a host different from the configured realm;
- treat a key or certificate URL from the token as trust.

Only the configured realm metadata and keys of that one issuer are used. After
the issuer comparison, the token is fully validated; a handler match alone is
not authentication.

### 4.7 Administrative MFA assurance

The interactive Commerce AppHost can opt into password-only staff access for
an isolated Development realm on loopback. This is the default for local
development. Set `Commerce__RequireMfa=true` to exercise the assurance
requirement below. Non-interactive Commerce browser tests retain MFA.
The local option does not change role, realm, audience or delegation checks.

Administrative API requests are admitted only through the assurance boundary
fixed by [Identity MFA and session assurance](../../../../docs/identity/mfa.md). The
Admin BFF enforces native ACR 2 and original `auth_time` freshness on every
administrative API request and before delegation. The Admin edge/BFF registers
`AddKeycloakAssurance()` and applies
`RequireKeycloakAssurance("2", TimeSpan.FromMinutes(5))` alongside the
platform-role policy. The helper accepts exactly one authenticated identity, one
matching `acr` and one integer `auth_time`; a missing, duplicate, malformed,
future or stale `acr` or `auth_time` is rejected before any token exchange or
forwarding. Native refresh may renew tokens but never renews the authentication
age. Only the Admin edge exposes administrative routes; login, logout and
session renewal remain native session operations, not a way to bypass the
administrative policy.

Keycloak's native standard token exchange produces ACR 1 even after a browser
ACR 2, while retaining the original `auth_time` and scoped roles. That is
documented non-browser grant behavior, not a reason to fabricate or copy
assurance claims. The exchanged Orders token therefore must not be required to
carry ACR 2, and no `acr` or other assurance claim may be invented, upgraded or
copied from the ingress token. The Orders HTTP host validates only the issuer,
audience, authorized party and role fixed by sections 5.1 and 5.2; it does not
recheck ACR 2. The customer edge has no ACR 2 requirement.

## 5. Service enforcement

### 5.1 Named issuer-bound handlers

Orders and Licensing register four named JWT bearer schemes using the existing
`AddKeycloakWebApiAuthentication`/`AddKeycloakAuthorization` conventions. Each
scheme is a full issuer-bound handler, not a permissive shared handler:

| Scheme                  | Realm               | Required issuer            | Required audience         | Required `azp`                | Surfaces                                       |
| ----------------------- | ------------------- | -------------------------- | ------------------------- | ----------------------------- | ---------------------------------------------- |
| `CommerceCustomerHttp`  | `commerce-customer` | configured customer issuer | `commerce-orders-http`    | `commerce-customer-gateway`   | Orders customer HTTP routes                    |
| `CommerceAdminHttp`     | `commerce-admin`    | configured admin issuer    | `commerce-orders-http`    | `commerce-admin-gateway`      | Orders admin HTTP routes                       |
| `CommerceOrdersGrpc`    | `commerce-admin`    | configured admin issuer    | `commerce-orders-grpc`    | `commerce-licensing-workload` | Orders `CheckCurrentEntitlement`               |
| `CommerceLicensingGrpc` | `commerce-admin`    | configured admin issuer    | `commerce-licensing-grpc` | `commerce-orders-workload`    | Licensing `GetCurrentLicense`, `VerifyLicense` |

Each scheme validates signature, exact `iss`, exact audience, exact `azp`,
`exp`, `nbf` and a bounded clock skew. `MapInboundClaims` stays false, so the
raw `sub`, roles and organization claims are interpreted explicitly. The
metadata, key material and allowed algorithms come from the configured realm,
never from the request.

### 5.2 Route- and RPC-specific enforcement

Authorization is selected by the route or RPC, not by the listener:

- a customer route requires `CommerceCustomerHttp` plus `commerce.customer`;
- an admin read route requires `CommerceAdminHttp` plus `CommerceOrdersRead`;
- the admin decision route requires `CommerceAdminHttp` plus
  `CommerceOrdersDecide`;
- the admin placement-evidence route requires `CommerceAdminHttp` plus
  `CommercePlacementRecord`;
- Orders `CheckCurrentEntitlement` requires `CommerceOrdersGrpc` plus
  `CommerceEntitlementCheck`;
- Licensing `GetCurrentLicense` requires `CommerceLicensingGrpc` plus
  `CommerceLicenseRead`;
- Licensing `VerifyLicense` requires `CommerceLicensingGrpc` plus
  `CommerceLicenseVerify`.

Token trust is never determined by the listener, port, route prefix or host
header. A token valid for one surface is not accepted on another. In
particular, an admin HTTP token with audience `commerce-orders-http` and `azp`
`commerce-admin-gateway` is rejected by both private gRPC schemes even though it
comes from the same realm, and a workload token is rejected by both HTTP
schemes.

Orders validates both delegated HTTP issuers. It must keep the customer and
admin principals distinct in authorization and audit. Only roles carried for the
`commerce-orders-http` service audience in the admin-issued token are mapped
into staff role principals; a customer-issued token, and a role for any other
audience, never populates a staff role even when the role name matches. Private
workload operation permissions are separate from staff roles.

Every Orders business HTTP endpoint also declares its Keycloak resource and
scope directly through FastEndpoints `Options(ep => ep.RequireProtectedResource(...))`.
Orders sends the delegated bearer token to the configured realm's Authorization
Services for a decision. A matching client role alone cannot grant access.

| Realm    | Resource             | Scopes           | Realm role required by Keycloak |
| -------- | -------------------- | ---------------- | ------------------------------- |
| Customer | `catalog`            | `read`           | `commerce.customer`             |
| Customer | `basket`             | `read`, `update` | `commerce.customer`             |
| Customer | `orders`             | `read`, `create` | `commerce.customer`             |
| Admin    | `admin-orders`       | `read`           | `CommerceOrdersRead`            |
| Admin    | `admin-orders`       | `decide`         | `CommerceOrdersDecide`          |
| Admin    | `placement-evidence` | `record`         | `CommercePlacementRecord`       |

The `admin-orders` read scope covers the Admin order list, order detail and
tenant catalog routes; the catalog has no separate resource, scope or grant.

Before enabling these endpoints, provision the listed realm roles and the
confidential `commerce-orders-http` client in each realm. Enable service accounts
and Authorization Services on that client. Import the [customer settings](../../../../src/aspire/Teck.Cloud.AppHost/Identity/Authorization/orders-customer.json)
in the customer realm and the [admin settings](../../../../src/aspire/Teck.Cloud.AppHost/Identity/Authorization/orders-admin.json)
in the admin realm. Use enforcing mode and remove any default grant-all policy.
Local Aspire, KIND and the Orders integration tests share one `teck-local` realm.
Its startup import combines both sets of permissions and defines matching realm
and client roles. User assignments remain explicit.
The signed Stripe webhook and private workload RPCs retain their own authentication.

### 5.3 Customer authorization and tenant scope

For a customer route, Orders must:

1. require the `CommerceCustomerHttp` scheme and the `commerce.customer`
   permission;
2. parse the native organization claim and require exactly one organization
   with a nonblank immutable UUID; absent, malformed or ambiguous membership is
   `403 forbidden`;
3. resolve that UUID through `ITenantDirectory` backed by
   `AddKeycloakTenantStore`; an unknown, disabled or inactive organization is
   `403 forbidden`;
4. establish `OperationScope.Tenant` with that UUID;
5. enforce ownership by the pair `(tenantId, sub)`. An order outside that pair
   is indistinguishable from an absent order and returns the scoped
   `404 not_found` where the matched operation declares it.

The basket is scoped to the authenticated `(tenantId, sub)` by construction:
both basket operations address only the caller's own basket and return its
`200` representation, including the untouched
`{selection: null, revision: 0, total: null}`; neither basket operation returns
`404`. The scoped `404 not_found` applies only to operations that declare it —
`listCommerceOrders`, `getCommerceOrder`, `createCommerceOrder`'s checkout
replay and the admin order routes — where an absent resource and one outside the
validated tenant and subject scope are indistinguishable.

The customer edge does not resolve or forward tenant authority. The organization
UUID travels only in the delegated token claims that Keycloak issued and that
the edge preserved.

### 5.4 Staff authorization and tenant scope

For an admin route, Orders must:

1. require the `CommerceAdminHttp` scheme and the route's named role and UMA
   protected-resource admission;
2. only after that role and UMA policy succeeds, enforce the Orders-owned
   primary staff grant for the authenticated staff issuer, immutable subject,
   permission and effective tenant scope before resolving or reading any tenant;
   missing grants are `403 forbidden`, oversized grant sets fail closed and
   unavailable grant authority is `503 dependency_unavailable`;
3. for tenant-scoped routes, resolve the URL `tenantId` through
   `OperationScope.AdministrativeTenant("tenantId", policy)`, where the policy is
   the same route role policy, require the canonical UUID (`400
   invalid_request` otherwise), resolve it through `ITenantDirectory` and reject
   an unknown, disabled or inactive tenant with `403 forbidden`;
4. establish the administrative tenant scope and perform only the bounded
   per-tenant operation in the OpenAPI contract.

The three discovery routes (`/organizations`, `/order-lookup/{orderId}` and
`/order-work-queue`) are the only documented exception to the one-tenant route
shape. They accept no tenant hint, authorize and resolve only the active
organizations explicitly granted to the staff principal, and never enumerate
unbounded organizations or return partial data. Exact order lookup returns the
same sanitized `404 not_found` response for unknown and out-of-scope orders.

Staff need no organization membership in the target tenant. The staff realm
never creates, aliases or translates a tenant: the URL UUID is the immutable
Keycloak organization UUID of the customer realm. Orders and Licensing both use
the customer-realm `ITenantDirectory`/`AddKeycloakTenantStore` resolution; there
is no staff-realm tenant registry and no claim that invents a tenant.

The audit actor is the authenticated `sub` under the applicable issuer: the
customer subject for a customer action and the staff subject for a staff action.
The actor never comes from the body, a header or the gateway.

### 5.5 Header, body and destination hygiene

The edge forwards only:

- the delegated `Authorization: Bearer <token>` that it just validated;
- `Accept`;
- `Content-Type` when the operation has a body;
- `Idempotency-Key` on `createCommerceOrder`, after validating its UUID shape;
- a correlation identifier (`X-Correlation-ID` only when it matches
  `^[A-Za-z0-9._-]{1,64}$`, otherwise a new value) and standard trace context;
- the raw allowed path, query string and request body.

The correlation and trace values are telemetry only and are never
authorization.

The edge strips, and never credits, at least: the inbound original
`Authorization`, `Cookie`, `Proxy-Authorization`, `X-Tenant-Id`, `X-Actor-Id`,
`X-Actor`, `X-Roles`, `X-Role`, `X-Organization`, `X-Organization-Id`,
`X-Forwarded-For`, `X-Forwarded-Host`, `X-Forwarded-Proto`, `X-Forwarded-Port`,
`Forwarded`, `X-Real-IP`, `X-Original-URL`, `X-Rewrite-URL`, `Host` as a
destination selector, and every other inbound security, context, tenant,
audience or forwarding header. Response `Set-Cookie` is stripped.

No client-supplied tenant, actor, role, permission, audience, issuer or
destination is an authority. No inbound forwarding header changes the scheme,
host, port, client IP, path or cluster. No request can select a different
destination.

### 5.6 Response hygiene and retries

YARP streams the Orders status, media type and body unchanged. It preserves
end-to-end headers including `Location` on a created order and `Retry-After`
on service errors. The gateway strips cookies, applies its cache policy and
leaves hop-by-hop headers to YARP. It never buffers or deserializes a service
response to decide the status or filter Problem Details fields.

Orders owns the operation contract, including `201` on create and `200` on
the other successful responses. A contract mismatch is a service defect.
Check the published schema and test the service response at its source.

Static success schema checks verify shape, not the absence of private data.
Orders owns the public projection: Admin omits license, provider references and
secret identifiers; neither audience receives internal desired generation or
dependency diagnostics. Runtime integration verifies these exclusions without
closing additive public schemas.

The gateway blocks upstream redirects (301, 302, 303, 307 and 308) and
returns its own sanitized `503 dependency_unavailable` without a destination.
Before a response starts, a YARP forwarding error can also produce a gateway
Problem. A downstream 4xx or 5xx, including one with no body, remains the
service response.

Orders supplies only public Problem Details. The HTTP status matches the
body's `status`. The top-level `code` stays stable. Validation may add an
`errors` array with a field name (`name`), public message (`reason`) and
`code`. Exclude raw binding errors, attempted values, dependency messages,
credentials and internal diagnostics at the service boundary.

Every authenticated response, including an error, carries
`Cache-Control: no-store`. Tokens, cookies, authorization headers and
`teck-commerce-error-code` raw dependency text are never logged; logging uses
redacted field names and correlation identifiers only.

The edge performs no automatic YARP retries, request hedging, circuit-breaker
replay or background re-send. A failed or ambiguous request is not retried by
the proxy; retry behavior belongs to the caller and to the idempotency rules
already frozen by v1.

### 5.7 License enrichment ownership

The edge holds no Licensing credential and performs no license lookup. The
customer license retrieval, initial-only `GetCustomerOrder` reread and
`confirmation` fail-closed behavior frozen by [README.md](../../README.md) are enforced
by the Orders HTTP host, which owns the public response projection and holds the
`commerce-orders-workload` private identity for Licensing. Public v1 shapes,
statuses, cursors, idempotency, revisions and the signed license envelope are
unchanged.

This relocation is required by section 7: no end-user or gateway token may be
presented at a private RPC. The edge remains a transparent single-operation
proxy; Orders remains the only owner of every public operation.

## 6. Error contract

### 6.1 Edge and service mapping

The frozen v1 table in [README.md](../../README.md) remains normative for codes, HTTP
statuses and gRPC pairs. This table fixes which layer produces each result. No
new code or pair is introduced.

| HTTP | `code`                   | gRPC status/code        | Cause at the edge or service                                                                                                                                                                                      |
| ---- | ------------------------ | ----------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 400  | `invalid_request`        | 3 `INVALID_ARGUMENT`    | Malformed UUID, body, query or required request data                                                                                                                                                              |
| 401  | `unauthenticated`        | 16 `UNAUTHENTICATED`    | Absent, malformed, unsigned, expired, not-yet-valid, wrong-issuer, wrong-audience, wrong-`azp` or wrong-realm credential; malformed token                                                                         |
| 403  | `forbidden`              | 7 `PERMISSION_DENIED`   | Authenticated caller lacks the route permission or named role; single-organization/active-directory failure; disabled/unknown target tenant; valid issuer refuses the requested exchange scope                    |
| 404  | `not_found`              | 5 `NOT_FOUND`           | Absent resource or a resource outside the caller's tenant and subject scope                                                                                                                                       |
| 409  | `idempotency_conflict`   | 6 `ALREADY_EXISTS`      | Same idempotency key with a changed basket revision                                                                                                                                                               |
| 409  | `stale_revision`         | 10 `ABORTED`            | Expected revision does not match current revision                                                                                                                                                                 |
| 409  | `invalid_transition`     | 9 `FAILED_PRECONDITION` | Illegal order-state transition or decision replay                                                                                                                                                                 |
| 422  | `unsupported_option`     | 9 `FAILED_PRECONDITION` | Offer or add-on not currently offered                                                                                                                                                                             |
| 503  | `dependency_unavailable` | 14 `UNAVAILABLE`        | Keycloak metadata/token endpoint, Orders, Licensing, tenant directory/cache or catalogue upstream unavailable; invalid TLS; malformed dependency response; exchange preservation failure; no valid catalogue copy |

The three 409 rows are the complete frozen 409 set: `idempotency_conflict`,
`stale_revision` and `invalid_transition` keep their existing statuses, shapes
and gRPC pairs. No other 409 code is introduced.

### 6.2 Layer behavior

- A missing, malformed, expired, wrong-issuer or wrong-audience bearer is
  `401 unauthenticated`. The edge does not exchange, forward or reinterpret it.
- An authenticated caller that lacks `commerce.customer` or the route's named
  staff role is `403 forbidden`. Orders independently enforces the same service
  permission; the gateway's success never grants it.
- An order outside the validated tenant and subject scope is `404 not_found`,
  the same shape as an absent order. The edge does not turn it into `403` or
  reveal whether the order exists elsewhere.
- An unavailable Keycloak metadata endpoint or token endpoint, an unavailable
  Orders or Licensing dependency, an unavailable tenant directory/cache, an
  invalid TLS peer, a malformed token response or a failed exchange
  preservation is sanitized `503 dependency_unavailable`. It is never a guessed
  `401`, `403` or `404`.
- A valid, authenticated identity provider refusal of the requested exchange
  audience or organization scope is `403 forbidden`, not `503`.
- The gateway checks the named route role for admission only. Orders
  independently checks that role before resolving tenant scope; the gateway does
  not authorize the service operation. It does not decide order state,
  approval, readiness, entitlement or idempotency; `404`, `409` and `422`
  business outcomes originate in Orders and pass through unchanged.
- The calling service validates private gRPC status and trailers. The gateway
  handles its own authentication, route and transport failures. It does not
  translate downstream HTTP errors into dependency failures.
- Problem `detail` is sanitized or absent. `403` does not disclose which
  internal role is missing; `404` does not disclose another tenant's resource;
  `503` does not disclose dependency text. `Retry-After` may be present on
  `503` as an integer.

**Per-operation service contract.** Orders must emit the status and code
pairs below. Contract checks enforce these declarations in the published
OpenAPI documents. The proxy does not maintain a second copy of this table.

| Operation (`RouteId`)          | Allowed error status and `code` pairs                                                                                                                                            |
| ------------------------------ | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `getCommerceCatalog`           | `401 unauthenticated`; `403 forbidden`; `503 dependency_unavailable`                                                                                                             |
| `getCommerceBasket`            | `401 unauthenticated`; `403 forbidden`; `503 dependency_unavailable`                                                                                                             |
| `putCommerceBasket`            | `400 invalid_request`; `401 unauthenticated`; `403 forbidden`; `409 stale_revision`; `422 unsupported_option`; `503 dependency_unavailable`                                      |
| `listCommerceOrders`           | `400 invalid_request`; `401 unauthenticated`; `403 forbidden`; `404 not_found`; `503 dependency_unavailable`                                                                     |
| `createCommerceOrder`          | `400 invalid_request`; `401 unauthenticated`; `403 forbidden`; `404 not_found`; `409 idempotency_conflict`, `stale_revision`, `invalid_transition`; `503 dependency_unavailable` |
| `getCommerceOrder`             | `400 invalid_request`; `401 unauthenticated`; `403 forbidden`; `404 not_found`; `503 dependency_unavailable`                                                                     |
| `listAdminCommerceOrders`      | `400 invalid_request`; `401 unauthenticated`; `403 forbidden`; `404 not_found`; `503 dependency_unavailable`                                                                     |
| `getAdminCommerceOrder`        | `400 invalid_request`; `401 unauthenticated`; `403 forbidden`; `404 not_found`; `503 dependency_unavailable`                                                                     |
| `decideAdminCommerceOrder`     | `400 invalid_request`; `401 unauthenticated`; `403 forbidden`; `404 not_found`; `409 stale_revision`, `invalid_transition`; `503 dependency_unavailable`                         |
| `recordAdminPlacementEvidence` | `400 invalid_request`; `401 unauthenticated`; `403 forbidden`; `404 not_found`; `409 stale_revision`, `invalid_transition`; `503 dependency_unavailable`                         |
| `getAdminCommerceCatalog`      | `400 invalid_request`; `401 unauthenticated`; `403 forbidden`; `503 dependency_unavailable`                                                                                      |

Keep the three `409` outcomes distinct. For example, basket updates can
report a stale revision. Only checkout can report an idempotency conflict.
The gateway preserves the exact service code.

## 7. Private workloads

### 7.1 Workload client matrix

Private RPCs use client-credentials workloads in the `commerce-admin` realm.
There is no end-user, edge or gateway token at a private RPC.

| Client                        | Realm            | Grant              | Audience                  | Authorized party              | RPC                                            | Operation permission                           |
| ----------------------------- | ---------------- | ------------------ | ------------------------- | ----------------------------- | ---------------------------------------------- | ---------------------------------------------- |
| `commerce-orders-workload`    | `commerce-admin` | client credentials | `commerce-licensing-grpc` | `commerce-orders-workload`    | Licensing `GetCurrentLicense`, `VerifyLicense` | `CommerceLicenseRead`, `CommerceLicenseVerify` |
| `commerce-licensing-workload` | `commerce-admin` | client credentials | `commerce-orders-grpc`    | `commerce-licensing-workload` | Orders `CheckCurrentEntitlement`               | `CommerceEntitlementCheck`                     |

The audiences are distinct and are not interchangeable. A token for
`commerce-licensing-grpc` is rejected by Orders, and a token for
`commerce-orders-grpc` is rejected by Licensing, even though both are issued in
`commerce-admin`. The `azp` must equal the workload client exactly.

### 7.2 Tenant binding and metadata

The workload principal and the validated request binding are the only tenant
authority. An end-user header is never accepted.

| Binding metadata                 | Orders `CheckCurrentEntitlement`                                                    | Licensing `GetCurrentLicense`                                                       | Licensing `VerifyLicense`                                                                                                                       |
| -------------------------------- | ----------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------- |
| `teck-commerce-tenant-id`        | Required, equals `tenant_id`                                                        | Required, equals `tenant_id`                                                        | Required, equals `expected_tenant_id`                                                                                                           |
| `teck-commerce-order-id`         | Required, equals `order_id`                                                         | Required, equals `order_id`                                                         | Optional, if present equals verified `LicenseClaims.order_id`                                                                                   |
| `teck-commerce-subscription-id`  | Required, equals `subscription_id`                                                  | Required, equals `subscription_id`                                                  | Required, equals `expected_subscription_id`                                                                                                     |
| `teck-commerce-desired-revision` | Required, equals request `desired_revision` (Orders desired entitlement generation) | Required, equals request `desired_revision` (Orders desired entitlement generation) | Optional historical header spelling; if present equals the verified signed `LicenseClaims.revision`, never a caller-selected desired generation |

Each call requires the scoped bearer workload token; bounded `grpc-timeout` and
standard trace context remain optional. Each binding is a unique canonical UUID
or canonical decimal `uint32` as appropriate. Reject missing required, duplicate,
malformed/noncanonical or mismatched bindings with `INVALID_ARGUMENT` and the
single `teck-commerce-error-code: invalid_request` trailer per existing rules;
absence of either optional VerifyLicense echo is valid. Other
`teck-commerce-*` request metadata, a signed-revision echo on the lookup RPCs,
and any attempt to supply desired generation as authority on VerifyLicense are
prohibited. No metadata arrives from a public edge, browser or arbitrary HTTP
caller. Verify the signed document and expected binding before comparing
optional claims echoes (no comparison against unverified claims; existing stable
document rejections stay unchanged).

Orders answers `CheckCurrentEntitlement` using authoritative primary state. It
verifies that the tenant exists and is active, the order belongs to that tenant,
the subscription belongs to the validated tenant and order, and the desired
entitlement generation is current and eligible under the paid, approved and
currently verified readiness rules. Do not substitute a replica, cache, stale
read model or caller assertion. Both Licensing RPCs, `GetCurrentLicense` and
`VerifyLicense`, require a current positive Orders `CheckCurrentEntitlement`
result for the validated binding before returning a license envelope or
effective claims, respectively. `GetCurrentLicense` uses the required request
generation and returns only the exact validated, active grant, or the existing
`NOT_FOUND` outcome for a scoped miss. `VerifyLicense` validates the signed
document and expected binding first and corroborates optional echoes only
against verified claims. It uses the verified license's binding and the grant's
existing entitlement-generation association for the Orders check, not a
caller-selected generation or the signed document revision as a generation. The
order revision, desired entitlement generation and verified document revision
are distinct. A valid signature or matching echo is not evidence of current
entitlement. Preserve all stable document rejections and the existing
unavailable outcome when the authoritative check cannot be completed; do not
turn unavailability into an ordinary miss or a positive result. Example for
review: internal generation `4` and verified document
revision `9` are distinct; `4` is the required echo for a lookup requesting
generation `4`, VerifyLicense can omit its revision echo or corroborate `9`, and
it cannot use `4` as generation authority. No RPC is emitted in this
documentation check.

### 7.3 Fail-closed identity and transport

Two failure classes stay separate:

- **Wrong identity or permission.** Wrong issuer, audience, `azp`, realm,
  signature or workload client, or missing operation permission, fails with
  `UNAUTHENTICATED` or `PERMISSION_DENIED` and the matching
  `unauthenticated`/`forbidden` trailer before any tenant, order, subscription
  or grant data read; no state changes. A malformed or mismatched binding
  remains `INVALID_ARGUMENT` with `invalid_request` under the existing binding
  rules. A well-formed authenticated and authorized binding that is not owned
  or visible remains `NOT_FOUND` with `not_found`; the authoritative scoped
  lookup may be needed to decide that miss. Do not reveal whether the resource
  exists outside scope, and do not mutate state on a miss.
- **Unverified or unavailable transport.** A protected connection is rejected
  before credential use when it is missing, plaintext where TLS is required, or
  fails certificate or hostname validation; a disallowed h2c destination is
  rejected the same way. The literal-loopback destination and loopback-bound
  listener requirements apply only to the isolated cleartext profile of
  section 8.4. A validated HTTPS destination may be any configured host and is
  not required to be loopback. The caller receives the safe `UNAVAILABLE`
  result with the `dependency_unavailable` trailer, or the HTTP boundary
  returns `503 dependency_unavailable`. It is never a positive entitlement
  result, a false `eligible: false`, an empty license or an auth success.

An HTTP bearer from the same realm is not accepted at a private RPC. A customer
or admin HTTP token is not accepted even if its signature validates, because
its audience and `azp` are wrong for the private scheme. The private listener
does not infer trust from the client certificate, network location, listener or
realm alone.

## 8. Credential-bearing transport

### 8.1 Exact transport profiles

The six configured hops are fixed by `edge-topology.json`:

| From                          | To                          | Wire   | Protected scheme | Fixture cleartext |
| ----------------------------- | --------------------------- | ------ | ---------------- | ----------------- |
| `storefront`                  | `commerce-customer-gateway` | `http` | `https`          | `never`           |
| `admin`                       | `commerce-admin-gateway`    | `http` | `https`          | `never`           |
| `commerce-customer-gateway`   | `commerce-orders-http`      | `http` | `https`          | `loopback-only`   |
| `commerce-admin-gateway`      | `commerce-orders-http`      | `http` | `https`          | `loopback-only`   |
| `commerce-orders-workload`    | `commerce-licensing-grpc`   | `grpc` | `https`          | `loopback-only`   |
| `commerce-licensing-workload` | `commerce-orders-grpc`      | `grpc` | `https`          | `loopback-only`   |

`protectedScheme: https` is the production requirement for every hop.
`fixtureCleartext: never` means the hop is validated HTTPS even in an isolated
fixture. `fixtureCleartext: loopback-only` is the only permission to use
cleartext, and only under the isolated profile below.

### 8.2 Service transport setting

`Commerce:ServiceTransport` is the Commerce transport selector for the four
Commerce-internal hops (the two edge→Orders hops and the two workload→service
hops). The Storefront/Admin→edge hops are always validated HTTPS and are not
covered by the isolated selector.

- default `Https`;
- only `Testing` and `Development` may select `IsolatedDevelopment`;
- `Production`, `Staging`, any unknown value or any disallowed environment/value
  combination fails startup before listeners are started, before any token is
  acquired and before any request is forwarded;
- a configuration reload that introduces an invalid value is rejected and does
  not replace the running valid configuration.

Commerce provides no ambient cleartext mode and adds no mesh configuration.
`Commerce:Identity:Transport` selects the Keycloak transport (see
[../../../../docs/identity/tenancy.md](../../../../docs/identity/tenancy.md)) and is not evidence that a
Commerce hop is protected. The two settings are validated independently.

### 8.3 HTTPS requirements

- The Next.js Storefront and Admin servers use validated HTTPS to their own
  edge, including in the assembled fixture. The certificate and hostname are
  verified with the configured trust; the fixture may install a disposable test
  trust, but certificate validation is never disabled.
- Outside the explicit isolated fixture, both edges use validated HTTPS to
  Orders, and both workload directions use certificate- and hostname-validated
  TLS over HTTP/2 gRPC.
- Public endpoints and both realm issuers are HTTPS.
- Keycloak fixtures keep the transport, issuer, audience and `azp` validation
  rules of [../../../../docs/identity/tenancy.md](../../../../docs/identity/tenancy.md) and
  [../../../../docs/identity/keycloak-authservices.md](../../../../docs/identity/keycloak-authservices.md) unchanged.
- A TLS failure at an HTTP boundary is sanitized `503 dependency_unavailable`;
  a private call fails with the safe `UNAVAILABLE` result and no positive
  answer.

### 8.4 Isolated loopback exception

Only these four hops may use cleartext in the isolated profile:

1. `commerce-customer-gateway` → `commerce-orders-http`;
2. `commerce-admin-gateway` → `commerce-orders-http`;
3. `commerce-orders-workload` → `commerce-licensing-grpc`;
4. `commerce-licensing-workload` → `commerce-orders-grpc`.

The exception is valid only when:

- the destination is an explicitly configured literal `127.0.0.1` or `::1`
  address, not a DNS name, wildcard address, public address, container service
  name or forwarded value;
- the destination port is explicitly configured;
- the receiving listener is bound to loopback only and is not exposed outside
  the host or the test network;
- the profile is `IsolatedDevelopment` and the environment is `Testing` or
  `Development`;
- no proxy, forwarded header or `Host` value can change the destination,
  scheme or trust decision.

There is no cleartext for storefront/admin → edge. There is no cleartext for any
other hop. There is no external exposure, no wildcard bind and no
forwarded-header credit in the isolated profile.

### 8.5 Startup, reload and listener validation

Before acquiring a token or forwarding a request, the process must validate:

- every configured destination URI, scheme, host and port;
- that an isolated cleartext destination is a literal loopback address;
- that only the four isolated hops of section 8.4 may have a cleartext listener,
  that each such listener is loopback-bound on the explicitly configured port,
  and that no other listener is cleartext;
- that every HTTPS listener has a valid certificate and key;
- that h2c is permitted only for the four isolated hops and only under
  `IsolatedDevelopment`;
- that no protected route is bound to an alternate port, and that the only
  cleartext receiver for a protected route is one of the four isolated loopback
  listeners of section 8.4.

Missing, invalid or disallowed destinations, bindings or certificates fail
startup. A reload validates the same rules before applying; an invalid reload is
rejected, not partially applied. The transport decision is made before
`AddCommerceOperationCredentials` can acquire or attach a token, so a
disallowed cleartext or invalid destination never receives a bearer. Only the
isolated loopback cleartext profile of section 8.4 is permitted; the public
Storefront and Admin to edge hops are always validated HTTPS.

The protected origin is the configured absolute origin and the actual bound
listener and TLS state. The process must not infer scheme, host or port from
`Host`, `X-Forwarded-Proto`, `X-Forwarded-Host`, `X-Forwarded-Port`,
`Forwarded` or `X-Real-IP`. A request that reaches a protected path on an
alternate port, or in cleartext anywhere other than at the four isolated
loopback cleartext receivers of section 8.4, is rejected before credential
parsing; it is not authenticated on the wrong listener and then rejected later.
Those four receivers accept cleartext only from the literal loopback address on
their explicitly configured port. The public Storefront and Admin to edge hops
remain validated HTTPS only, and every other protected path and alternate port
remains rejected.

## 9. API catalogue

### 9.1 Cluster and contract identity

There is one cluster/contract identity per `(service, API major version)` per
gateway. A cluster is a contract identity, not a deployment inventory: two
deployments of the same version may differ in build or replica count only if
they serve the same compatible document identity, version and operation set.

The gateway uses its own versioned route table. The separate diagnostic
listener accepts explicit `Commerce:ApiCatalog:Documents` and
`Commerce:ApiCatalog:Clusters` bindings for testing multiple contracts. The ID is
`<service>-v<major>`. Service names start with a lowercase ASCII letter and
use lowercase ASCII letters, digits and single hyphens between segments.
Major versions are positive integers without leading zeros. Each document
declares its service, major version, matching cluster ID and permitted operation
IDs. Multiple releases may point to the same service origin through distinct
cluster IDs. Adding a catalogue entry does not add a public proxy route.

The v1 documents are:

| Cluster / document ID | Service     | Major version | Document path                |
| --------------------- | ----------- | ------------- | ---------------------------- |
| `orders-v1`           | `orders`    | 1             | `/openapi/orders-v1.json`    |
| `licensing-v1`        | `licensing` | 1             | `/openapi/licensing-v1.json` |

`orders-v1` is the only business cluster for the public routes and is used by
both edges. Only isolated diagnostics can list Licensing, which has no public
business routes. A future `orders-v2` must have a distinct
cluster ID, distinct routes and a distinct document identity; replicas of
`orders-v1` and `orders-v2` are never mixed behind one cluster.

### 9.2 Service publication

The owning service publishes its own versioned document from its owning host at
the fixed path `/openapi/{id}.json`, served only on the service's private
listener/cluster network. The raw document stays private. A gateway retrieves it from the
trusted origin over the validated service transport and never forwards
browser credentials. It exposes only the projection described below.

The document must declare:

- `openapi` 3.x;
- `info.version` whose major matches the document's `majorVersion`;
- `x-teck-document-id` exactly equal to the document ID.

The service owns the source document. The gateway never accepts a
caller-supplied URL.

### 9.3 Exposure and listener

Set `Commerce:ApiCatalog:Enabled=true` and configure the trust fingerprint
to serve `/scalar/` and `/openapi/orders-v1.json` over gateway HTTPS.
The feature defaults off. The Customer gateway exposes the six partner
operations. The Admin gateway limits the nine staff operations to loopback.
Neither surface challenges readers for a password. The gateway selects
operations by exact path, verb and ID, then includes only referenced schemas.
It never serves an unfiltered document when projection fails.

Try It uses the corresponding Keycloak realm's authorization-code flow with
S256 PKCE. Register a public `storefront-scalar` or `admin-scalar` client
with the exact gateway `/scalar/` redirect and web origin. Use the same
audience, role mappings and staff assurance as the matching web client.
Storefront requests `openid organization`, Admin requests `openid`.
Only an enabled gateway catalogue admits its additional Scalar client as
an authorized party. Protected operations retain their full API policies.

An explicit `Commerce:ApiCatalog:ListenUrl` instead selects the Admin
diagnostic listener in Development or Testing. It requires a separate
loopback HTTPS socket, configured document bindings and server certificate.
It is read-only and has no Try It or public gateway surface.

### 9.4 Allowlist and fetch

The gateway loads an allowlist of document metadata from trusted configuration:
document ID, owning service, major version, cluster origin and expected cluster.
It fetches only the fixed path `/openapi/{id}.json` on that origin. It never
accepts a user URL, user `$ref`, user token or request-selected origin, and it
does not follow redirects. Incoming credentials are never forwarded.

The fetched document is validated before use:

- only `200` and `304` are accepted;
- the body is at most 1 MiB;
- XML, HTML, non-JSON, malformed JSON and non-OpenAPI payloads are rejected;
- `x-teck-document-id` must equal the requested ID;
- `info.version` must declare the matching major version;
- every `$ref` must be local; an external `$ref` is rejected;
- every OpenAPI 3.1 Schema Object reference must otherwise resolve inside the
  same validated document, including `$dynamicRef`/`$dynamicAnchor` resolution
  and any `$id` base-URI change. Absolute, relative-to-another-base, file,
  `http(s)`, `data` or otherwise external references, unresolved local
  references, `$id` base-URI changes that alter resolution, and dynamic anchors
  that escape the document are rejected;
- validation and rendering never fetch, resolve or proxy a reference outside
  the document — no network, file-system or user-supplied resolution — and a
  document that cannot be fully validated under that confinement is not served
  or cached;
- `servers` entries are stripped, so clients never call a backend origin;
- documented operations must belong to the declared service contract; an
  operation outside it is rejected;
- an unexpected ID or version never replaces good bytes.

### 9.5 Gateway-owned fetch and cache (TECCL-12 execution rule)

The catalogue is implemented with repository-pinned `Scalar.AspNetCore` 2.21.0
and `MapScalarApiReference` using `AddDocument` calls in ordinal (not culture)
order of document ID and
`WithOpenApiRoutePattern("/openapi/{documentName}.json")`.

There is no MMLib/yarp-swagger adapter, no build-time document bundling and no
generated manifest. A small gateway-owned fetch/cache lives in the existing
shared gateway project. It owns its `HttpClient` configuration and does not
reuse a user-scoped client.

Cache semantics per validated source binding:

The cache key and entry identity are the validated source binding
`{documentId, owning service, majorVersion, clusterId, configured cluster
origin, effective upstream trust policy}`. The trust-policy component covers
the active TLS trust store/CA set, the hostname-verification policy and the
identity of the configured client/server authentication material used for that
fetch. Stored bytes, `ETag`/validators, the validated timestamp and any
in-flight refresh belong to that binding only. Every fetch and refresh starts
under the trust generation active at that moment and records that generation.
A trust-policy rotation retires the affected pooled connections, so no new
fetch can reuse a connection authenticated under the superseded policy, and
the gateway starts new fetches only under the active trust generation. If
trusted configuration changes any component of the binding — a removed key, a
changed origin, a changed major version, a changed document ID or any
trust-policy change — the gateway evicts the entry, never serves bytes or
validators fetched under the old binding, aborts or rejects the in-flight
refresh, and accepts a refresh result only when it was started under the
still-active trust generation. A result started under an older generation can
never populate the new binding, replace stored bytes or refresh freshness. A
document is never reused across bindings or document IDs.

- one in-flight refresh per key; concurrent misses wait for that refresh and do
  not start parallel fetches;
- `If-None-Match` with the stored `ETag`; a `304 Not Modified` refreshes
  freshness only when it answers this entry's own matching conditional request
  for the same validated source binding and the entry is still the active
  same-binding entry. A `304` without that matching conditional request, or for
  a nonactive or evicted entry, is a malformed dependency response, does not
  refresh freshness, and fails closed under the existing sanitized rules;
- a 2 second deadline per refresh and a 1 MiB maximum body;
- validation failure (XML, HTML, invalid OpenAPI, unexpected ID, unexpected
  version, external, unresolved or escaping reference, oversize or timeout)
  never replaces good bytes;
- a fresh validated document is served for 60 seconds (TTL);
- after TTL, a transient failure may serve the last validated document for at
  most 10 minutes counted from the last validated `200` or matching `304`, with
  exactly `Warning: 110 "Response is stale"`;
- a cached document is never shared across document IDs;
- no valid copy, or a copy older than the 10 minute stale limit, is a sanitized
  `503 dependency_unavailable` with no upstream body or detail;
- an unknown or configuration-removed ID is `404`; its cache entry is evicted,
  it is removed from the Scalar document list, and its last-good bytes are never
  revived;
- there is no fallback manifest, no combined document and no fallback from one
  ID to another;
- no user credential, Basic header, token or cookie is written into a document,
  error or log.

Runtime enforcement of the catalogue confinement and trust-generation rules in
this section is TECCL-12 verification. The static checker over the checked-in
public documents validates only those documents; it is not runtime proof of the
gateway's fetch, cache, connection or trust-policy behavior.

### 9.6 Rendering

The catalogue renders each allowlisted document together under the same Scalar
surface but does not merge their paths. Each document keeps its own base
document, identity and operation set. The selector shows only currently valid
allowlist keys; a removed key disappears rather than falling back to stale
bytes.

### 9.7 Fixture acceptance

The catalogue acceptance uses isolated fixture documents `orders-v1` and
`orders-v2`, each served by a distinguishable HTTP stub per cluster. These
fixtures exist only for the isolated catalogue test; there is no production
Orders v2 route or cluster. The fixture must prove:

- correct name, version and ID for both documents;
- each document is fetched from and labelled with its intended cluster;
- `ETag`/`If-None-Match` returns `304` and reuses the stored bytes;
- XML, HTML, invalid JSON and a wrong ID or version fail validation; a warm
  cache keeps the last good document and a cold cache returns `503`;
- the stale window ends at 10 minutes, with `Warning: 110 "Response is stale"`
  before the limit and `503` after it;
- a mis-versioned document is rejected;
- a removed key returns `404`, is evicted and is not served from last-good
  cache;
- anonymous reads succeed without a browser login challenge,
- non-document paths return `404` and unsupported methods return `405`;
- the backend server origin is stripped and no Basic header or password reaches
  the stub or a log.

Backend fetches use normal hostname and chain verification. A disposable test
trust may be installed for the fixture certificate; certificate validation is
never disabled. The fixture browser may accept the disposable development
certificate only inside its isolated context.

## 10. Wolverine and published v1 broker compatibility

The published events remain exactly:

- `commerce.license-desired.v1` (Orders → Licensing);
- `commerce.license-state.v1` (Licensing → Orders).

They keep their existing exchange, queue, routing, message identity
(`messageId`), deduplication behavior and baseline `application/json` wire
shape and content type. Neither the v1 JSON Schemas nor the v1 examples,
fixtures or public HTTP may change.

This JSON compatibility is the only explicit exception to the default binary
serializer for published Commerce events. MemoryPack remains the default for
other Wolverine messages, and it does not replace the RabbitMQ envelope/header
format, the event identity or EF outbox persistence. The outbox still commits
the event with the business transaction; the inbox still deduplicates on the
stable message ID.

Executable encoded-bytes and replay proof belong to TECCL-12; this contract
neither adds nor replaces that proof. No public v2 event is introduced.

## 11. Sanitized examples

All values below are placeholders. Example UUIDs are not real identifiers.
`<redacted>` stands for a value that must never appear in a document, log or
fixture. No password, private key, refresh token or real access token is shown.

### 11.1 HTTP allow and deny pairs

Customer allow: create an order with an idempotency key.

```http
POST /v1/commerce/orders HTTP/1.1
Host: api.example.com
Authorization: Bearer <redacted>
Accept: application/json
Content-Type: application/json
Idempotency-Key: 44444444-4444-4444-8444-444444444444
X-Correlation-ID: 55555555-5555-4555-8555-555555555555

{"basketRevision": 3}
```

```http
HTTP/1.1 201 Created
Content-Type: application/json
Cache-Control: no-store

{"order":{"orderId":"0f0e0d0c-0b0a-4999-8877-665544332211","subscriptionId":"1a1b1c1d-2e2f-4a3b-8c4d-5e6f708192a3","tier":"shared","addOnCodes":[],"total":{"amountMinor":1000,"currency":"USD"},"status":"pendingPayment","revision":1,"createdAt":"2026-11-23T19:00:00Z","updatedAt":"2026-11-23T19:00:00Z","license":null},"checkoutUrl":"https://checkout.stripe.com/c/pay/cs_test_shared_example"}
```

The body is the frozen `CreateOrderResponse` envelope `{order,
checkoutUrl}`; the exact checked-in fixture is
`example-checkout-created-shared.json` (`example-checkout-pending.json` shows
the same envelope with `checkoutUrl:null` while checkout is unavailable).

Customer deny: absent credential.

```http
GET /v1/commerce/basket HTTP/1.1
Host: api.example.com
Accept: application/json
```

```http
HTTP/1.1 401 Unauthorized
Content-Type: application/problem+json
Cache-Control: no-store

{"type":"https://api.teck.cloud/problems/unauthenticated","title":"Authentication required","status":401,"code":"unauthenticated"}
```

Customer deny: authenticated without `commerce.customer`.

```http
GET /v1/commerce/basket HTTP/1.1
Host: api.example.com
Authorization: Bearer <redacted>
Accept: application/json
```

```http
HTTP/1.1 403 Forbidden
Content-Type: application/problem+json
Cache-Control: no-store

{"type":"https://api.teck.cloud/problems/forbidden","title":"Not permitted","status":403,"code":"forbidden"}
```

Customer deny: another tenant's or subject's order, or an absent order.

```http
GET /v1/commerce/orders/22222222-2222-4222-8222-222222222222 HTTP/1.1
Host: api.example.com
Authorization: Bearer <redacted>
Accept: application/json
```

```http
HTTP/1.1 404 Not Found
Content-Type: application/problem+json
Cache-Control: no-store

{"type":"https://api.teck.cloud/problems/not-found","title":"Resource not available","status":404,"code":"not_found"}
```

Customer deny: replay with a different basket revision.

```http
POST /v1/commerce/orders HTTP/1.1
Host: api.example.com
Authorization: Bearer <redacted>
Content-Type: application/json
Idempotency-Key: 44444444-4444-4444-8444-444444444444

{"basketRevision": 4}
```

```http
HTTP/1.1 409 Conflict
Content-Type: application/problem+json
Cache-Control: no-store

{"type":"https://api.teck.cloud/problems/idempotency-conflict","title":"Idempotency key conflict","status":409,"code":"idempotency_conflict"}
```

The other frozen 409 outcomes use the same shape:
`{"status":409,"code":"stale_revision"}` for an optimistic revision mismatch
and `{"status":409,"code":"invalid_transition"}` for an illegal or replayed
state transition.

Customer deny: dependency unavailable.

```http
HTTP/1.1 503 Service Unavailable
Content-Type: application/problem+json
Cache-Control: no-store
Retry-After: 2

{"type":"https://api.teck.cloud/problems/dependency-unavailable","title":"Dependency unavailable","status":503,"code":"dependency_unavailable"}
```

Admin allow: record the final decision.

```http
POST /v1/admin/commerce/tenants/11111111-1111-4111-8111-111111111111/orders/2b3c4d5e-6f70-4a1b-9c2d-3e4f50617283/decision HTTP/1.1
Host: api.example.com
Authorization: Bearer <redacted>
Content-Type: application/json

{"decision":"approve","reason":"Verified purchase order and tenant intent.","expectedRevision":2}
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store

{"orderId":"2b3c4d5e-6f70-4a1b-9c2d-3e4f50617283","subscriptionId":"4c5d6e7f-8091-4b2c-8d3e-4f5061728394","tier":"dedicated","addOnCodes":["replicaReadAccess"],"total":{"amountMinor":3500,"currency":"USD"},"status":"pendingReadiness","revision":3,"createdAt":"2026-11-23T19:05:00Z","updatedAt":"2026-11-23T20:05:00Z","payment":{"status":"paid","paidThrough":"2026-12-23T20:00:00Z"},"approval":{"status":"approved","actorId":"f0e1d2c3-b4a5-4968-8778-99aabbccddee","reason":"Verified purchase order and tenant intent.","occurredAt":"2026-11-23T20:05:00Z"},"fulfillment":{"status":"awaitingEvidence","placementId":null,"evidenceReference":null,"observedAt":null,"failureCode":null},"audit":[{"orderId":"2b3c4d5e-6f70-4a1b-9c2d-3e4f50617283","actorId":"f0e1d2c3-b4a5-4968-8778-99aabbccddee","action":"approve","reason":"Verified purchase order and tenant intent.","occurredAt":"2026-11-23T20:05:00Z"}]}
```

The body is the full frozen `AdminOrder`; the exact checked-in fixture is
`example-admin-order-approved.json` (also the `AdminOrderApproved` response
example in `admin.openapi.yaml`). The request URL, body and `expectedRevision`
are the checked-in `example-admin-decision-approve.json`; the decision advances
that order from revision 2 to 3.

Admin deny: the same decision request with an authenticated caller that lacks
`CommerceOrdersDecide`.

```http
POST /v1/admin/commerce/tenants/11111111-1111-4111-8111-111111111111/orders/2b3c4d5e-6f70-4a1b-9c2d-3e4f50617283/decision HTTP/1.1
Host: api.example.com
Authorization: Bearer <redacted>
Content-Type: application/json

{"decision":"approve","reason":"Verified purchase order and tenant intent.","expectedRevision":2}
```

```http
HTTP/1.1 403 Forbidden
Content-Type: application/problem+json
Cache-Control: no-store

{"type":"https://api.teck.cloud/problems/forbidden","title":"Not permitted","status":403,"code":"forbidden"}
```

Admin deny: a second decision with that request is final.

```http
HTTP/1.1 409 Conflict
Content-Type: application/problem+json
Cache-Control: no-store

{"type":"https://api.teck.cloud/problems/invalid-transition","title":"Order state does not allow this operation","status":409,"code":"invalid_transition"}
```

### 11.2 Token exchange

Customer ingress claims. The token is a `commerce-customer` access token for
the `storefront` web client, with the selected organization claim.

```json
{
  "iss": "https://id.example.com/realms/commerce-customer",
  "sub": "<redacted-subject>",
  "aud": ["commerce-customer-gateway"],
  "azp": "storefront",
  "organization": { "acme": { "id": "11111111-1111-4111-8111-111111111111" } },
  "exp": 1790000000
}
```

The customer edge validates it, then exchanges it in the same realm with its
confidential `commerce-customer-gateway` client, requesting the Orders audience
and preserving the selected organization.

```http
POST /realms/commerce-customer/protocol/openid-connect/token HTTP/1.1
Host: id.example.com
Content-Type: application/x-www-form-urlencoded

grant_type=urn:ietf:params:oauth:grant-type:token-exchange
&client_id=commerce-customer-gateway
&client_secret=<redacted>
&audience=commerce-orders-http
&subject_token=<redacted>
&subject_token_type=urn:ietf:params:oauth:token-type:access_token
&requested_token_type=urn:ietf:params:oauth:token-type:access_token
&scope=organization%3Aacme
```

```json
{ "access_token": "<redacted>", "expires_in": 300, "token_type": "Bearer" }
```

The response has no `refresh_token` and no cached copy is kept. The exchanged
token is validated before forwarding; its claims must match:

```json
{
  "iss": "https://id.example.com/realms/commerce-customer",
  "sub": "<redacted-subject>",
  "aud": ["commerce-orders-http"],
  "azp": "commerce-customer-gateway",
  "organization": { "acme": { "id": "11111111-1111-4111-8111-111111111111" } },
  "exp": 1790000000
}
```

The admin flow is the same exchange in `commerce-admin`, with client
`commerce-admin-gateway`, ingress `azp: "admin"` and no `scope` parameter. Its
delegated token has `azp: "commerce-admin-gateway"`, audience
`commerce-orders-http`, and no organization authority.

### 11.3 Private gRPC

Orders → Licensing `GetCurrentLicense`:

```http
:method: POST
:scheme: https
:path: /teck.cloud.commerce.licensing.v2.Licensing/GetCurrentLicense
:authority: commerce-licensing-grpc.internal.example:443
authorization: Bearer <redacted>
teck-commerce-tenant-id: 11111111-1111-4111-8111-111111111111
teck-commerce-order-id: 22222222-2222-4222-8222-222222222222
teck-commerce-subscription-id: 33333333-3333-4333-8333-333333333333
teck-commerce-desired-revision: 4
grpc-timeout: 2S
```

The workload token claims include `iss` = the `commerce-admin` issuer,
`aud: ["commerce-licensing-grpc"]`, `azp: "commerce-orders-workload"` and the
`CommerceLicenseRead` permission. A successful response has `grpc-status: 0`.
An authorization failure returns a trailer such as:

```http
grpc-status: 7
teck-commerce-error-code: forbidden
```

Licensing → Orders `CheckCurrentEntitlement`:

```http
:method: POST
:scheme: https
:path: /teck.cloud.commerce.orders.v2.Orders/CheckCurrentEntitlement
:authority: commerce-orders-grpc.internal.example:443
authorization: Bearer <redacted>
teck-commerce-tenant-id: 11111111-1111-4111-8111-111111111111
teck-commerce-order-id: 22222222-2222-4222-8222-222222222222
teck-commerce-subscription-id: 33333333-3333-4333-8333-333333333333
teck-commerce-desired-revision: 4
grpc-timeout: 2S
```

Its token has `aud: ["commerce-orders-grpc"]`,
`azp: "commerce-licensing-workload"` and `CommerceEntitlementCheck`. Orders
answers from its authoritative primary; an unavailable primary is
`grpc-status: 14` with `teck-commerce-error-code: dependency_unavailable`, never
a false `eligible` value.

Neither direction accepts an end-user token, an edge token or an HTTP bearer
merely because it was issued in `commerce-admin`.

### 11.4 Catalogue

A reader requests the partner document without credentials.

```http
GET /openapi/orders-v1.json HTTP/1.1
Host: 127.0.0.1:8443
```

```http
HTTP/1.1 200 OK
Content-Type: application/json
Cache-Control: no-store

{"openapi":"3.1.0","info":{"title":"Commerce Orders service","version":"1.0.0"},"x-teck-document-id":"orders-v1","paths":{"/v1/commerce/catalog":{"get":{"operationId":"getCommerceCatalog"}}}}
```

A stale but still valid cached document is served with:

```http
Warning: 110 "Response is stale"
```

Scalar is available at `/scalar/` on the same gateway. It uses the current
gateway as the API origin. No service origin or external reference is
published.

## 12. Negative fixtures and verification

Run `bun run verify:contracts:all` from the repository root.
[Topology tests](../topology.test.mjs) bind each route to the published
operations and check token, transport and catalogue policy. [Published v1
tests](../published.test.mjs) pin each OpenAPI structure except for approved
prose and validate the active Admin catalog operation inside the eleven-operation
inventory. [Fixture
tests](../fixtures.test.mjs) check product-family compatibility and legacy
omission; [order tests](../orders.test.mjs) check family identity, history and
rejection of guessed legacy identity. Buf checks API compatibility. [Descriptor
tests](../../grpc/descriptors.test.mjs) check the compiled v2 API against its
published baseline.

Use the following mutations when reviewing a change to these checks.

| Rejecting mutation                                                                                                                                              | Diagnostic must name                                           |
| --------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------- |
| A route references a cluster that is not in `documents` (`orders-v9`)                                                                                           | `unknown cluster` and the offending cluster ID                 |
| The same `operationId` is mapped twice                                                                                                                          | `duplicate` and the operation ID                               |
| An OpenAPI operation has no route                                                                                                                               | `missing` and the operation ID                                 |
| A public route maps to a non-Orders cluster (`licensing-v1`)                                                                                                    | `only Orders` and the offending route/cluster                  |
| A token profile puts `storefront` in `commerce-admin`, or an admin/workload principal in `commerce-customer`                                                    | `cross-realm` and the realm/requester                          |
| A document's `documentId`, `clusterId` and `${service}-v${major}` disagree (`orders-v2`, version 1)                                                             | `documentId`, `clusterId` or `version` and the offending value |
| A transport profile changes `protectedScheme` from `https` to `http`                                                                                            | `protectedScheme` and the `(from, to)` pair                    |
| `catalogue.admin.listener` is not `loopback`                                                                                                                    | `catalogue.admin.listener`                                     |
| Orders v2 gains an extra RPC such as `GetCatalog`                                                                                                               | `Orders v2`, `rpc` or the offending RPC name                   |
| Orders v2 changes `desired_revision` from field `4` to `5`                                                                                                      | `desired_revision must use field number 4`                     |
| Orders v2 changes `csharp_namespace` to `Teck.Cloud.Commerce.Orders.V1`                                                                                         | `csharp_namespace` or `V2`                                     |
| Licensing v2 removes `LicenseClaims.key_id = 7`                                                                                                                 | `LicenseClaims` or `key_id`                                    |
| A product-family response example has an invalid `productFamilyId` or `offerId`                                                                                 | `productFamilyId` or `offerId` and the offending value         |
| The active Admin catalog operation changes its path, permission, errors, schema, examples or loopback-only documentation, or is exposed on the customer surface | `admin catalog` and the violated invariant                     |

These checks also reject unknown top-level topology keys, unknown route or
document fields, duplicate `(method, path)` pairs, a non-uppercase method, a
wildcard path, a missing `clusterId`/`documentPath`/`documentId`, a wrong
`documentPath`, a duplicate document ID or path, a non-loopback Admin catalogue
listener, a mismatched PKCE client, a non-`anonymous` catalogue auth value, a
missing v2 proto, an unparseable v2 proto, a v2 `proto2` syntax, a missing
`GrpcServices="None"` harness entry, and a v1 package/namespace or message
drift that the v2 files copy. The published and fixture tests validate the
active Admin catalog operation inside the eleven-operation inventory and reject
any change to its permission, error set, schemas, examples, generated client or
loopback-only staff documentation scope.

The checks cover the contract. Runtime routing, Keycloak configuration, TLS
deployment and the remedy for a live v1 consumer need separate evidence.

## 13. Non-goals

This addendum does not define, implement or authorize:

- application, endpoint, proxy or catalogue code;
- runtime persistence, read models, migrations, background jobs or Wolverine
  handler code;
- Aspire composition, containers, local orchestration or fixture wiring;
- deployment manifests, Kubernetes, GitOps, mesh policy, network policy,
  ingress or secret provisioning;
- RabbitMQ exchange, queue, binding or broker configuration;
- reopening a published v1 contract, schema, example, fixture or Problem table,
  except for the narrow product-family response-field and staff catalog
  operation exception in section 1.1.1;
- a public v2 route, a public v2 event or a replacement for a historical v1
  gRPC package;
- a public issue, provider/consumer sign-off or rollout approval.

Implementation work that consumes this contract must supply its own runtime,
integration and deployment evidence. No statement here is evidence that a
route, token exchange, transport certificate, catalogue listener or live
cutover has actually been exercised.
