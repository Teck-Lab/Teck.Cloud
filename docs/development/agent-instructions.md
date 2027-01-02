# Scoped agent instructions

## How to use the hierarchy

Start with root AGENTS.md. Read ancestor instructions and the closest instructions
for the files being changed. Read another area's file when the task crosses that
boundary, such as implementing a repository and its integration tests.

Follow documentation links for the responsibility at hand. A list of links is a
routing map, not an instruction to load every page and all of its references.
Read enough of the canonical contract to implement the change correctly; context
saving must not hide relevant tenant, transaction, authentication or test rules.

This layout avoids putting all detail in root instructions. Tools differ in how
they discover nested instructions; agents that do not load them automatically must
follow the root routing map explicitly. Instructions guide implementation; compiler,
analyzer, architecture, behavioral and CI checks provide enforcement.

## OpenSpec lifecycle

Use [the project configuration](../../openspec/config.yaml) for substantive
features. Reuse an existing change and link it from the issue. Keep the approved
behavior stable while refining the implementation. For example, moving basket
removal from an icon to a menu is an iteration if it remains accessible. Removing
the ability to delete an item or adding a new pricing API changes the contract.
Revise and review only the affected requirements and their dependent tasks.

Check off demonstrated tasks as work progresses. Before final review, compare
the assembled implementation and tests with the active scenarios. The final
author runs `openspec archive <change>` in the delivery branch once all required
work is accepted. Review the resulting canonical specs and archive together with
the code. Avoid replaying an already synced delta. Changes without behavioral
deltas must explicitly declare `skip_specs: true`. Leave incomplete work active
and identify the missing evidence. Never complete checkboxes based on merge
status alone. Run `bun run verify:openspec` before submitting the final revision.

## Verify a contract before claiming it works

For an answer or implementation that depends on existing behavior, inspect the
actual definitions first. Follow inherited interfaces/base classes, call sites,
DI and configuration entry points, and the test that exercises the behavior.
Read the corresponding Monorepo implementation and its migration decision when
porting a foundation feature. Do not infer an API from a class name or a passing
fixture test.

For a change, write down the affected contract and the smallest test that could
falsify it. Include the alternate path that matters: tenant/global scope,
read/write registration, optional connection fallback, soft/hard deletion,
rollback, or cache miss. Run a real boundary test where storage or transport is
part of the claim. Architecture fixtures prove that a rule detects examples;
they do not prove a service calls the rule or wires the correct runtime.

Before reporting completion, compare implementation, registration, documentation
and tests against each acceptance criterion. State which checks ran, their result,
and the exact behavior still unverified. An unrun integration or service test is
an open gap, even when the shared library builds.

## Existing boundaries

| Location                               | Responsibility                                         |
| -------------------------------------- | ------------------------------------------------------ |
| Root AGENTS.md                         | Tooling, safety, quality floor and task routing        |
| src/services                           | Service layout, slices and communication contract      |
| src/services/commerce/orders           | Orders capabilities, adapters and host                 |
| src/services/commerce/licensing        | Entitlement projections, issuance and private RPCs     |
| src/services/gateway                   | YARP edge policy and document catalogue                |
| src/shared                             | Shared dependencies and Commerce.Contracts             |
| src/shared/SharedKernel.Core           | Domain primitives and framework-neutral contracts      |
| src/shared/SharedKernel.Persistence    | EF, specifications, transactions, isolation and caches |
| src/shared/SharedKernel.Infrastructure | Auth, HTTP validation, messaging and observability     |
| src/apps and src/packages              | Web/mobile ownership and shared TypeScript boundaries  |
| src/aspire                             | AppHost profiles, local resources and lifecycle        |
| tests                                  | Test contract, common tooling and coverage             |
| tests/unit, integration, architecture  | Boundary-specific evidence                             |
| tests/e2e, then web or kubernetes      | Assembled/deployed behavior and resource ownership     |
| tests/fixtures                         | Test-only composition and substitutions                |
| deployment                             | Environment overlays and candidate manifests           |
| .github and tools                      | CI, supply-chain controls and repository automation    |
| contracts                              | Versioned schemas, transport definitions and fixtures  |
| docs                                   | Canonical documentation and instruction upkeep         |

## Canonical documents by concern

Read these when changing the corresponding behavior, rather than copying their
contents into more instruction files:

| Concern                                            | Source                                                                                                                                          |
| -------------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------- |
| Transport contracts and examples                   | [Contract index](../../contracts/README.md)                                                                                                     |
| Layout, Nx graph and ownership                     | [architecture](../architecture/overview.md)                                                                                                     |
| Change plans, behavior specs and proof feasibility | [OpenSpec project guidance](../../openspec/config.yaml), [CI](../delivery/ci.md), [testing](../testing/strategy.md)                             |
| Domain/Application/Infrastructure/Host and slices  | [service structure](../architecture/service-structure.md)                                                                                       |
| HTTP validation, message validation and ErrorOr    | [validation](validation.md), [HTTP results](dotnet-quality.md#erroror-at-the-http-boundary)                                                     |
| YARP forwarding and gateway-owned operations       | [gateway instructions](../../src/services/gateway/AGENTS.md), [Commerce edge](../../contracts/commerce/http/v1/edge-and-service-http.md)        |
| Web clients and shared packages                    | [web authentication](../services/commerce/web.md), [package boundaries](../architecture/frontend-structure.md)                                  |
| Shared contracts and actual wiring                 | [foundation](../shared-kernel/foundation.md), [runtime](../shared-kernel/runtime.md), [migration audit](../archive/infrastructure-migration.md) |
| CQRS, domain/integration events, transactions      | [messaging](../architecture/messaging.md), [runtime](../shared-kernel/runtime.md)                                                               |
| Tenant authority and isolation                     | [multi-tenancy](../architecture/multi-tenancy.md)                                                                                               |
| Identity authentication and organization lookup    | [Keycloak composition](../identity/keycloak-authservices.md), [identity tenancy](../identity/tenancy.md)                                        |
| Read/write loading and projections                 | [specifications](../architecture/specifications.md)                                                                                             |
| Redis, distributed/output caching                  | [caching](../shared-kernel/caching.md), [Sentinel](../platform/redis-sentinel.md)                                                               |
| OTEL, logs, health and redaction                   | [observability](../platform/observability.md), [health](../platform/health.md)                                                                  |
| Test selection, mocks and data                     | [testing](../testing/strategy.md), [tooling](../testing/tooling.md)                                                                             |
| Analyzer/package/build enforcement                 | [.NET quality](dotnet-quality.md), [coverage](../testing/coverage.md)                                                                           |
| Aspire and deployed KIND tests                     | [local development](local-development.md)                                                                                                       |
| CI, provenance and deferred work                   | [CI](../delivery/ci.md), [supply chain](../delivery/supply-chain.md), [roadmap](../delivery/ci-roadmap.md)                                      |

## New service layers

Start with the [repository generators](service-templates.md) and adapt the
generated layer guidance to the real service responsibilities.

Follow the [canonical service layout](../architecture/service-structure.md#layout) for Orders, Licensing
and future stateful services. Link it from each layer. Business services use
Domain, Application, Infrastructure and Host. Add AGENTS.md in each real project
directory, adapt checklists to actual responsibilities, and link to canonical
documents. Gateways and Keycloak have separate responsibilities. A stateless worker
declares a service-root service-layout.json whose
full contents are exactly {"kind":"stateless-worker"}. It requires Application,
Infrastructure and Host, permits Domain to be absent, and skips the stateful
architecture-suite requirement. Unknown or malformed markers fail; never infer the
exception from a service name. For the normal
src/services/<domain>/<service>/<Service>.Domain layout, the docs prefix is
../../../../../docs/. Verify it after choosing the real paths.

A service-root file is useful only for service-specific contracts, ownership and
local commands. It should not repeat the parent service policy.

### Domain/AGENTS.md

- Group Domain source under Aggregates/<Aggregate>/ or Common/; do not create top-level Entities, ValueObjects, DomainEvents, Errors or Services folders.
- State this service's invariants and capability boundaries. Use explicit aggregate roots; mutate children through the root. Factories return ErrorOr for expected invariant failures, with stable errors beside the aggregate (including string-length limits).
- Use Ardalis.SmartEnum only for finite choices with domain behavior or metadata; use plain enums for simple choices. See [aggregate-first Domain guidance](../architecture/service-structure.md#aggregate-first-domain-and-errors).
- Keep domain events local and framework-neutral; do not depend on Application, Infrastructure, Host, EF/transport adapters or another service's implementation.
- Link the domain/event and tenant contracts relevant to these entities.
- Point to focused unit tests and the service's architecture tests.

### Application/AGENTS.md

- Put each command/query, validator and handler together under <Capability>/Features/<UseCase>/V<n>; keep Ports, Responses, ReadModels, Mapping and EventHandlers capability-scoped. Root C# files are limited to the six names in the canonical guide.
- Own deterministic message validation beside the Application command/query; external-event validators belong in the consuming capability's EventHandlers/IntegrationEvents area. Do not duplicate tenant authority or Domain invariants in validators. See [validation boundaries](validation.md).
- Use Wolverine CQRS and ErrorOr for application results. Domain owns invariant errors; Host owns transport status mapping.
- Query handlers use read repositories. Command handlers use tracked aggregate
  loading and the scoped IUnitOfWork; preserve Wolverine transaction ownership.
- Describe validated operation scope and local-to-integration event translation.
- Keep service EF contexts, mappings and migrations in Infrastructure. Handlers use application ports, not DbContext directly.
- Link specifications, messaging, tenancy and the relevant unit/integration suites.

### Infrastructure/AGENTS.md

- State the service-owned write/read contexts, EF configurations, migration target and provider-specific adapters.
- Keep handlers behind Application ports; infrastructure implements those ports and depends inward on Application/Domain.
- Link [migration guidance](database-migrations.md), persistence, tenancy and integration tests.
  Require unmodified EF output. Reject custom migration SQL and manual edits.
  Link the [database logic exception policy](database-migrations.md#database-logic-exceptions)
  for evidence of EF limitations and explicit human owner approval.

### Host/AGENTS.md

- Name the inbound adapters under `Http/<UseCase>/` and `Grpc/`. Point to the
  caller under `Infrastructure/Clients/<Dependency>/` and its Application port.
- For HTTP operations, link [FastEndpoints and typed results](../architecture/service-structure.md#http-endpoints-and-typed-results)
  and [shared validation](validation.md#http-requests). Keep Host validators
  transport-only and omit them when binding suffices; map Application validation
  failures and expected failures through the service's public Problem contract.
  Declare Keycloak permissions directly on protected endpoints. Keep service RPCs
  private and translate only Application validation failures at their adapter.
- Link [generated OpenAPI](../architecture/service-structure.md#api-documentation) for document
  ownership and Scalar exposure. An RPC-only host needs no public HTTP operation.
- Wire trusted auth/scope, the distinct read/write contexts and native inbox/outbox.
- Keep concrete mappings and provider-specific migrations service-owned; document
  the candidate image's migration mode and failure behavior.
- Use shared health, OTEL/Serilog and Sentinel composition rather than duplicating it.
- Link actual integration, Aspire acceptance and deployment checks plus Nx targets.

Create these files with the first slice and verify their instructions against the
actual references, DI registrations and tests. Do not claim a provider, protocol,
permission boundary or architecture rule works merely because a file requires it.

## Maintenance

Keep root instructions small. Put a rule in the narrowest directory that owns it;
repeat only a critical boundary invariant when necessary to prevent misuse.
Prefer a short checklist and links over copied examples, package version tables,
service inventories or historical discussions.

For changed instructions:

1. Check their parent and affected children for conflicts.
2. Resolve every local Markdown link relative to its containing file.
3. Keep scope-specific links reachable from the root map.
4. Update stale canonical statements exposed by the change.
5. Run formatting checks. Runtime tests are needed when implementation changes,
   not simply because instruction prose changed.
