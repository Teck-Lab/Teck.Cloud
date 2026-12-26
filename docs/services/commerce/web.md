# Commerce web authentication

Storefront and Admin are separate Next.js App Router applications. Each owns its
own better-auth 1.7.28 instance in `src/apps/<app>/src/server/auth.ts`, its own
confidential Keycloak client, its own auth-only PostgreSQL database/role and its
own cookies. Neither app connects to commerce service databases, the broker or a
gateway store. Business data is reached only through the matching customer/admin
gateway with a Keycloak bearer token.

## Language and appearance

Both web apps use next-intl without locale prefixes. The sign-in page and
sidebar offer English and Danish plus a light or dark theme. The server reads
`teck-locale` and `teck-theme` on each request. These host-only preferences last
one year, default to English and light, and are independent of authentication.
The local apps share preferences because both use the same host on different ports.
The sign-in action passes the locale to Keycloak with `ui_locales`.

Each app owns `src/i18n/en.json` and `src/i18n/da.json`. Shared component labels
live in `@teck/ui/lib/preferences`. Keep message keys and placeholders in sync.
Format prices in the selected locale without converting currencies. Keep tenant
aliases, IDs and user-entered values unchanged.

## Runtime configuration and initialization

The server reads these process variables only when authentication is first used
at runtime. Importing a page, action or route during `next build` must not read
configuration, fetch the issuer or open the auth database.

| Variable                 | Purpose                                                                |
| ------------------------ | ---------------------------------------------------------------------- |
| `BETTER_AUTH_URL`        | Exact public app origin, also the callback and trusted origin.         |
| `BETTER_AUTH_SECRET`     | App-specific session/encryption key, at least 32 characters.           |
| `AUTH_DATABASE_URL`      | PostgreSQL URL for this app's auth-only database.                      |
| `KEYCLOAK_ISSUER`        | Realm issuer, for example `https://identity.example.test/realms/teck`. |
| `KEYCLOAK_CLIENT_ID`     | This app's confidential Keycloak client id.                            |
| `KEYCLOAK_CLIENT_SECRET` | The matching client secret; server-only.                               |
| `COMMERCE_GATEWAY_URL`   | This app's matching gateway origin (used by the gateway client).       |

`readAuthEnv` rejects missing/blank values, non-PostgreSQL data URLs, secrets
shorter than 32 characters, URLs with credentials/query/fragment, and HTTP URLs
that are not explicitly loopback. Errors name only the variable. `getAuth()` is
lazy and caches one process-scoped instance; a missing configuration fails the
protected path closed instead of creating a memory/cookie fallback.

HTTPS is required except for an explicitly isolated loopback HTTP origin. Cookies
are `Secure` whenever the configured base URL is HTTPS, which is every deployed
environment. In the loopback exception the browser and server share the same
host and no external traffic is admitted.

## Keycloak OIDC flow

- `genericOAuth` with the `keycloak` helper performs realm issuer discovery.
  Before dispatching the callback, each app requires the configured issuer,
  discovery JWKS, the configured client audience and nonce verification.
  Better Auth verifies the ID-token signature, issuer, audience and nonce before
  writing the account; an unverified profile field cannot identify the grant.
- The authorization-code flow always uses PKCE. The redirect URI is exactly
  `${BETTER_AUTH_URL}/api/auth/callback/keycloak`; the client registrations are
  separate and confidential.
- Both apps request `openid profile email`. Storefront adds `organization:*`.
  The sidebar lists memberships from the verified login, initially sorted by alias.
  Before calling the gateway, Storefront obtains a single-tenant token. On a
  switch, it verifies the submitted UUID against those memberships, refreshes
  with `organization:<alias>` and checks the returned subject, issuer, alias and
  UUID before rotating the session grant. The gateway still enforces membership. No tenant hint, header,
  URL parameter or email is trusted.
- Admin never sends an organization scope. A tenant UUID chosen inside Orders
  identifies only the gateway operation target.
- Sign-in and sign-out are same-origin server actions. The action checks the
  configured app origin (`Origin`, else `Sec-Fetch-Site: same-origin`) and allows
  only a relative same-app return path. The sign-in action calls
  `auth.api.signInSocial` with `provider: "keycloak"`; the sign-out action calls
  `auth.api.signOut` without forwarding provider tokens.
- The app never asks Keycloak for a token in the browser. Keycloak issues the
  gateway-audience bearer through the normal client/audience mapper.

## Better Auth HTTP surface

Only `GET /api/auth/callback/keycloak` is routed to the Better Auth handler.
There is no catch-all Better Auth route. Every other path under `/api/auth`,
including `/api/auth/get-access-token` and `/api/auth/refresh-token`, returns 404
even with a valid session. The callback route rejects non-matching paths itself
and returns 503 without details if runtime configuration is unavailable.

## Sessions, cookies and disabled features

The instance disables password authentication, implicit account linking,
account-cookie transport and session cookie caching. Better Auth encrypts access
and refresh tokens. The callback strips the ID token before account persistence.

| Boundary      | Storefront               | Admin         |
| ------------- | ------------------------ | ------------- |
| Cookie prefix | `teck-storefront`        | `teck-admin`  |
| Session field | `commerceOrganizationId` | none          |
| Scopes        | base + one org hint      | base          |
| Gateway       | customer gateway         | admin gateway |

Cookies are host-only (no cross-subdomain cookies), `HttpOnly`, `SameSite=Lax`,
`Secure` for HTTPS, and scoped to `/`. `trustedOrigins` contains only the
configured app origin. The two apps use distinct secrets, cookie prefixes and
auth databases, so starting one app with the sibling's session cookie establishes
no session.

## Callback grant and organization binding

Both apps capture the tokens of the verified callback in request-local state. The
session-create hooks bind that grant to the new session and user, and Storefront
binds `commerceOrganizationId` to the initial membership. The server-side grant
holds the active selection separately. Each downstream access token has one claim entry:

```json
{ "organization": { "<alias>": { "id": "<organization-uuid>" } } }
```

## Gateway bearer retrieval

`getGatewayAccessToken(headers)` in each app:

1. Resolves the session with `auth.api.getSession({ headers })`.
2. Reads its own expiring grant from the existing app-owned `verification` table.
   An app-specific HMAC keys the row to the session and user. A repeat sign-in
   can replace the shared account's tokens but cannot replace another grant.
3. Checks issuer, subject and, for Storefront, the session's canonical organization
   UUID. An expired access token can only be renewed with that session's refresh
   token. Compare-and-swap rotation prevents a stale refresh overwriting a newer one.

The returned token is sent only as `Authorization: Bearer ...` from Next to the
matching configured gateway with `cache: "no-store"`. It is never returned to the
browser, logged, serialized in React props or written to browser storage. No
session cookie is forwarded and Next does not mint local identity tokens.

No session or no valid session grant means no gateway request; sign in again for
legacy sessions or invalid grants. An auth-store transport failure raises
`AuthUnavailableError`, which the UI shows as temporary unavailability without
a gateway call. Gateway 401 requires sign-in; 403 shows
denied. Mutations are never retried on either. The gateway validates the
incoming bearer and exchanges it for the Orders HTTP audience. Orders
validates the exchanged token and enforces the endpoint's [Keycloak resource
and scope](../../identity/keycloak-authservices.md#service-authentication-and-authorization),
tenant and ownership requirements. The browser never receives a service token.

## Opaque browser scopes

Only opaque HMAC values reach browser storage.

- Checkout intents, Storefront only:
  `base64url(HMAC-SHA-256(BETTER_AUTH_SECRET, JSON.stringify(["checkout-intents:v1", issuer, subject, organizationId])))`.
  The issuer and subject come from the callback grant; the organization is the
  active membership UUID. This scope is independent of pagination.
- Pagination cursor history, both apps:
  `base64url(HMAC-SHA-256(BETTER_AUTH_SECRET, JSON.stringify(["pagination-session-scope:v1", app, issuer, userId, sessionId, organizationId ?? ""])))`.
  Cursor history is keyed by this opaque value plus the current `baseHref`.

Neither scope exposes raw claims, session ids, bearer/refresh tokens, cookies,
provider URLs or licenses.

## Database schema and migrations

Each app has a checked-in initial schema generated by the pinned better-auth
1.7.28 CLI:

- `src/apps/storefront/migrations/0001_better_auth.sql`
- `src/apps/admin/migrations/0001_better_auth.sql`

They contain only `user`, `session`, `account` and `verification` plus their
indexes. Storefront's `session` additionally has the nullable
`commerceOrganizationId` column. This repair uses the existing schema; it adds no
column, table or migration.

`src/server/auth-cli.ts` exports an eager Better Auth instance solely for the CLI
(`tools/run-auth-migration.mjs` -> `auth migrate --config ./src/server/auth-cli.ts
--yes`). The Next runtime never imports it. `src/server/auth.ts` stays lazy so
`next build` does not connect to PostgreSQL, Keycloak discovery or the gateway.

Application startup never runs migrations and never falls back to memory or a
cookie store. `bun run db:migrate:auth` (or the `db:migrate:auth` Nx target) is
the explicit operation. The checked-in SQL and a fresh `auth migrate` were
verified to produce the same schema; a second migrate run reports no changes.

## Known boundaries

Production Keycloak clients, audience mappers, secrets, database provisioning and
HTTPS ingress are deployment responsibilities. This slice proves fixture-level
session/account/token behaviour without a live provider. Real OIDC, gateway
checkout and computed styles remain Stage 3 acceptance.
