# .NET business services and gateways

Start new stateful services and supported slices with the
[service generators](../../docs/development/service-templates.md). Check the
generated handler, model, route, Keycloak grants, tenant and actor ownership.
Replace starter logic before publication. Keep the existing service's code
generation and messaging configuration when adding a slice.

Before changing a service, read the [canonical layout](../../docs/architecture/service-structure.md#layout)
and the relevant layer instructions. Check [architecture](../../docs/architecture/overview.md#service-conventions)
for boundaries and [package selection](../../docs/development/dotnet-quality.md#packages-and-source-generators)
before adding dependencies or custom framework code. See [Orders](commerce/orders/AGENTS.md),
[Licensing](commerce/licensing/AGENTS.md) and [gateways](gateway/AGENTS.md).
When adding its real Domain/Application/Infrastructure/Host projects, add focused
AGENTS.md files using [the layer checklist](../../docs/development/agent-instructions.md#new-service-layers).
Do not create empty projects just to host instructions.

- Stateful business services use Domain, Application, Infrastructure and Host.
  The only worker exception is a service-root service-layout.json with the exact
  contents {"kind":"stateless-worker"}; it requires Application/Infrastructure/Host,
  may omit Domain and skips the stateful architecture-suite requirement. Unknown or
  malformed markers fail; names do not select the exception. SharedKernel.Persistence
  is reusable infrastructure, not a replacement for service Infrastructure.
- Keep each command/query, validator and handler together under
  Application/<Capability>/Features/<UseCase>/V<n>. See the canonical guide for
  allowed capability folders and root files. See [validation boundaries](../../docs/development/validation.md)
  for HTTP and Wolverine validator behavior. No references to another service's
  implementation or from Application to Infrastructure/Host.
- Domain files live under Aggregates/<Aggregate>/ or Common/, grouped by aggregate.
  Domain owns its invariants and stable ErrorOr errors. Application handlers use
  read/write repositories, IUnitOfWork and ErrorOr.
  Wolverine owns CQRS and transactional inbox/outbox; query handlers must not receive
  write access. See the [aggregate and error conventions](../../docs/architecture/service-structure.md#aggregate-first-domain-and-errors).
- Business HTTP operations use standard FastEndpoints, generated discovery and
  source-generated JSON. Keep HTTP adapters thin. Avoid a custom
  endpoint hierarchy or second mediator. Put each endpoint and its models in
  `Http/<UseCase>/`. Use FastEndpoints even for webhooks and private HTTP handlers.
  Use `Version(...)` and generated OpenAPI. Do not map Minimal API handlers or
  maintain document JSON by hand. The Admin gateway hosts the Commerce Scalar
  catalogue. Keep framework-owned gRPC, YARP, Scalar and
  health-check registrations on their native middleware.
- Use the [validation boundaries](../../docs/development/validation.md). Keep
  deterministic input rules in Application validators beside the owning message,
  keep Host validators transport-only and map public fields at the adapter. Send
  expected use-case outcomes through ErrorOr and reserve exceptions for unexpected
  failures and classified dependency faults.
- For protected business HTTP endpoints, declare the Keycloak resource and scope
  directly with `Options(ep => ep.RequireProtectedResource(resource, scope))`.
  Follow [Keycloak composition](../../docs/identity/keycloak-authservices.md).
  Keep the issuer, audience, tenant and ownership checks. Provision the matching
  Authorization Services permissions and test both grant and denial.
- Put inbound RPCs in `Host/Grpc/`, outgoing calls in `Infrastructure/Clients/<Dependency>/`
  and their interfaces in `Application/<Capability>/Ports/`. Configure listeners
  from deployment settings. Keep the read and write mappings separate and run
  migrations only through the write context. Follow [database migrations](../../docs/development/database-migrations.md)
  for EF scaffolding, Wolverine storage and the deployment job. Keep generated
  files untouched. Reject manual edits and custom migration SQL in review.
  Use C# and EF Core first. For database logic exceptions, require evidence of
  the EF limitation and explicit human owner approval before implementation.
- For events/transports read [messaging](../../docs/architecture/messaging.md): local domain
  events, explicit RabbitMQ integration routes, gRPC synchronous service calls.
- For tenant-owned features read [multi-tenancy](../../docs/architecture/multi-tenancy.md).
  Both read/write paths enforce validated scope; migrations remain service-owned.
- For host composition read [shared runtime](../../docs/shared-kernel/runtime.md),
  [health](../../docs/platform/health.md) and [observability](../../docs/platform/observability.md).
- Prefer supported generation/static loading; retain EF/JIT today without claiming
  full Native AOT. Add unit, real Testcontainers and architecture tests with the
  first slice; actual assembled journeys use Aspire E2E.
- Each csproj participates in Nx; the Host image is the deployable/release unit.
  Keep the Dockerfile, Dockerfile.dockerignore and Nx container:build target inside
  the Host. Follow [container images](../../docs/development/service-templates.md#container-images).
  Only select the dev target explicitly for local diagnostics.
  Reconcile legacy inconsistencies before copying code or architecture tests.
