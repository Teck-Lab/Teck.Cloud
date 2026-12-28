# Test layers

See [test tooling](tooling.md) for Shouldly, NSubstitute, fixture generators,
FastEndpoints fixtures and MTP-compatible coverage conventions.

| Layer               | Location                                | Nx target        | Environment                                          |
| ------------------- | --------------------------------------- | ---------------- | ---------------------------------------------------- |
| Unit                | tests/unit for .NET; colocated TS tests | test             | No infrastructure                                    |
| Architecture        | tests/architecture                      | test             | Dependency/architecture rules                        |
| Service integration | tests/integration                       | test:integration | Testcontainers; WebApplicationFactory or Kestrel     |
| Application E2E     | tests/e2e/web                           | test:e2e         | Aspire-managed stack; browser/API assertions         |
| Kubernetes E2E      | tests/e2e/kubernetes                    | test:kubernetes  | Aspire/KIND with deployed candidate manifests/images |

Repository tooling tests are a separate Node.js lane, not an Nx test target. From
the repository root, install the pinned workspace dependencies with
`bun install --frozen-lockfile`, then run `bun run test:tooling`. This invokes
Node's built-in `node:test` runner for `tools/*.test.mjs`; coverage report merging,
PR-title validation, CI workflow checks and service-layout checks are among its
tests. CI runs this lane independently of `bun run test` (Nx project tests) and
`bun test` (Bun's native test runner). Use the pinned Node and Bun versions from
`.node-version` and `package.json`. The .NET xUnit/MTP guidance in [test tooling](tooling.md) does not apply to these scripts.

Core and Infrastructure unit tests plus Persistence/Infrastructure integration
suites are installed. They use real PostgreSQL, Redis and RabbitMQ Testcontainers
and a test-only FastEndpoints WebApplicationFactory host under tests/fixtures.
The verify:static target checks generated Wolverine handlers without the runtime
compiler. Shared-layer ArchUnitNET checks and reusable service rules with compiled negative
fixtures are installed. A multi-app integration fixture
is not evidence of app isolation or a journey through the assembled Aspire stack.
Mobile testing is undecided; its Nx project can add a runner and targets later.

Each service or gateway integration suite owns one app and the real dependencies
needed for the claim. Use `Commerce.IntegrationTests` for the remaining
cross-host contracts. Keep single-app cases in the owning suite and browser
journeys in `Commerce.E2ETests`.
Drive the public entry point and verify committed observable effects through
fresh contexts or connections. Use Testcontainers for dependencies, not Aspire;
tests without external dependencies need no container. Reuse framework fixtures,
isolate data and bound readiness and cleanup.

Application E2E owns one Aspire lifecycle for journeys that need the actual
frontend (when present), gateways and services. Keep API-only journeys at the
API boundary; Next.js browser journeys use TypeScript Playwright via Nx/Bun.
.NET may own foundation journeys, including the Keycloak/BFF protocol browser fixture.

`bun run nx run Commerce.E2ETests:test:e2e --skipNxCache` exercises shared and
dedicated checkout, staff approval, readiness and license download against the
real gateways and services. The payment provider and placement operator are
fixture-owned. Linux prerequisites are Docker, a reachable
`TECK_REDIS_ADVERTISED_HOST`, `certutil`, locked workspace and .NET restores,
and `bun run playwright install chromium`. The runner creates temporary trust
and credentials and retains only per-tier results in `TestResults/`. After the
fixture build, use `bun run tests/e2e/web/Commerce.E2ETests/run.mjs --verify-failed-setup`
to require Licensing to reject the untrusted Keycloak authority and check teardown.

Reserve KIND for deployed workloads and cluster behavior. Tests run candidate
images using actual `deployment/` manifests through the deployed gateway,
including operator behavior where relevant. An Aspire-generated chart cannot
validate different repository manifests. Follow the [KIND policy](../delivery/ci.md#kind-policy)
for mode selection. Static manifest checks do not prove live CRDs. Check that the sandbox
kernel/runtime supports the requested cluster features; report missing capabilities
instead of weakening the proof.

Implement small RED/GREEN slices at the smallest real boundary that can expose
the defect; run assembled journeys before acceptance where the behavior crosses
apps. When moving a test, retain every observable assertion, including negative
cases and theory rows, until a runnable equivalent exists. Match test and coverage
scope when comparing timings; never skip or narrow tests or exclude coverage to
meet a timing target. Timing is not a gate. An infrastructure failure or zero
tests is not behavioral RED; report the missing prerequisite and unverified proof.
Unit/architecture targets are cacheable with complete inputs; live
integration/E2E/Kubernetes tests default to no cache and bounded concurrency.
Keep project concurrency at two for `bun run test:integration` and
`bun run affected:integration`.

## Event and service-transport coverage

Follow [messaging](../architecture/messaging.md#required-proof-with-the-first-service). Unit tests
cover internal domain events and translation into integration contracts. Architecture
and route tests prevent domain events from leaving their owning service. Integration
tests use database/RabbitMQ Testcontainers and actual gRPC boundaries; cover outbox
rollback/recovery, duplicates, local translator recovery, tenant isolation, deadlines
and committed consumer effects. Use WebApplicationFactory for the external HTTP
adapter and Kestrel where real HTTP/2, gRPC or TLS behavior matters. Aspire E2E
starts the actual communicating services rather than replacing broker/gRPC hops with
local dispatch. Shared tests cover durable delivery/retry, save-then-throw rollback, physical
envelope deduplication and pending outbox recovery after broker outage/application
restart. Abrupt process-kill windows, duplicate business intents and live gRPC/TLS
tests remain required with real services; see [shared runtime](../shared-kernel/runtime.md).

## Multi-tenant coverage

Follow [multi-tenancy](../architecture/multi-tenancy.md#required-proof). Exercise two tenants with
overlapping identifiers across both database contexts, gRPC and durable messaging.
Include forged/missing context, detached writes, concurrent scopes, replay and
cache/idempotency isolation. Verify the actual authorization and tenant boundaries,
not a mock or tests that only exercise permissive test configuration. For denied
access, prove no protected data access or mutation as well as the expected status.
Aspire E2E proves isolation through actual ingress.

The Redis Sentinel E2E suite now boots the real Aspire AppHost and verifies primary-loss recovery. See [local Sentinel](../platform/redis-sentinel.md) for its advertised-host prerequisite; HTTP gateway output-cache tests remain focused Testcontainers integration tests.

## Independent reads and current authority

For a service replica claim, pause replay on a disposable, independent replica,
commit a write on the primary and use fresh read contexts with separate read-only
credentials. Prove the read stays stale without falling back to the primary and
catches up after replay resumes. Verify migrations and writes stay on the owning
primary and reads stay tenant-scoped. A physical placement standby proves placement,
not a service read path; neither a mock nor a stale projection proves replica lag.

For current entitlement, exercise the actual authority path: an eligible but
stale projection must not override a newer ineligible generation on the primary.
Assert the old entitlement is rejected, not merely that the projection is stale.

Existing `CommerceAuthorityTests` in `tests/integration/Commerce.IntegrationTests`
covers the primary-authority stale-projection rejection when run through
`bun run nx run commerce-backend-integration:test:integration` (or
`bun run test:integration` for all integration projects). The Orders service replica test
pauses WAL replay on its own standby. The placement standby remains a separate proof.

## Integration test lifetimes

Orders and Licensing run up to two collections at once. Each gateway permits four.
Each assembly provisions its own Keycloak realm and users once. Independent classes
can overlap. The Orders authority collection runs alone for the stale-read snapshot.
The Licensing denial collection runs alone while removing and restoring roles
on the shared Orders service account. Other collections can still overlap each other.
Commerce runs two collections at a time so isolated schema migration tests can
overlap with the assembled stack. Cases that share that stack still run serially.
Snapshot tests invalidate only the connection pools for their own database.

In SharedKernel.Infrastructure, put tests that launch Chromium against Keycloak
in `KeycloakBrowserGroup`. It runs alone within that assembly so other fixtures
cannot change Docker networks mid-navigation. Keep class-owned realms and fresh
browser contexts. Never replay a sign-in POST to recover a missing response.

Persistence runs up to two individual tests concurrently and creates
its EF schema once. Durable checkout tests migrate the Orders write database
and seed shared and dedicated placement targets once per class.
Each test receives private PostgreSQL copies named `test_<guid>`. Keep the template
idle and connect to the maintenance database to create and drop copies. Roles
are server-wide, so avoid changing shared role definitions. Use fresh services
for replication and failures that affect a server.

Durable checkout cases each get a private RabbitMQ virtual host and a separate
Redis logical database and pub/sub prefix. Dispose the application before deleting
the virtual host. Never reassign a Redis database during the class lifetime.
The suite disposes both containers at teardown. Tests that stop the broker
or exercise replication keep their own containers.

## Identity acceptance

The browser journey provisions one Aspire stack. Separate browser contexts exercise
customer and administrator access to the same records before tenant suspension.
On logout failure, check the navigation status/path list and masked screenshot in
the application job's TestResults. Never upload raw authentication traces.

The native identity suite uses the same built Keycloak theme and realm in all
three lanes. Local Commerce and SharedKernel Testcontainers tests prepare their
own Keycloak image for the checkout and theme sources, then verify the image
used by the running container. GitHub Actions keeps its prepared image, and
SharedKernel's explicit KETE image override is unchanged.
Testcontainers owns provider/store/event/MFA integration; Aspire owns
the real browser BFF, token exchange, gRPC and scoped-persistence journey; KIND
deploys the canonical identity overlay plus the same test application image.
See [identity composition](../identity/keycloak-authservices.md), [MFA](../identity/mfa.md),
[tenant authority](../identity/tenancy.md) and [event recovery](../identity/events.md).
These are reusable foundation proofs, not invented production business services.

The Infrastructure integration runner limits concurrent collections to two.
Each collection still owns its real dependencies; this bounds simultaneous
Keycloak/database/broker instances on developer machines and CI without narrowing
the suite or coverage scope. Install the pinned Playwright Chromium browser before
running browser-bearing integration tests; CI handles that prerequisite.
