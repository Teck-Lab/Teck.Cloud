# Repository architecture

One Nx workspace coordinates native language toolchains. Migrate selected business
features deliberately from Teck.Monorepo, one verified feature at a time.

- `src/apps/<app>` contains the Next.js applications and Keycloak theme.
- src/services/<domain>/<service>: service-owned Domain/Application/Infrastructure/Host projects;
  add layers only for actual responsibilities.
- src/services/gateway/<gateway>: customer/admin gateways.
- src/packages/<package>: TypeScript package with its own package.json.
  The design-tokens package owns the shared semantic light/dark palette.
- src/shared/<project>: narrowly scoped .NET library with its own csproj.
- src/aspire/<project>: AppHost composition and service defaults.

Directories are reserved without manufacturing empty application projects. Share
API clients, contracts and platform-independent logic deliberately. Keep web/native
UI implementations separate where appropriate. App packages own their framework
dependencies so mobile modules do not leak into web bundles.

## Shared frontend packages

- `@teck/design-tokens` owns the platform-neutral palette. Edit `tokens.json`.
  The build generates CSS for web and JavaScript for native clients.
- `@teck/styles` owns web typography, spacing, control dimensions and the
  Tailwind preset. Import `@teck/styles/css` after any starter styles and
  use `@teck/styles/tailwind` as a preset. Include the UI sources in content scanning.
- `@teck/ui` provides source-only React DOM components and blocks. Web apps
  compile the TSX and own page layouts, validation and service interactions.
- `@teck/ui-native` provides React Native components and blocks using the
  same neutral tokens. Keep native dependencies out of web bundles.

The Keycloak theme's Docker build context and source fingerprint include
`design-tokens`, `styles` and `ui`. Declare workspace dependencies for each
consumer and check Nx affected selection for each shared input.

## Service conventions

See [the service structure](service-structure.md) for project responsibilities,
capability-based features, persistence, messaging, migrations and the service test
contract. Follow [package and generator guidance](dotnet-quality.md#packages-and-source-generators)
when selecting dependencies. [Service instructions](../src/services/AGENTS.md)
link each layer to its implementation rules.

The selected service stack is FastEndpoints with standard endpoint classes,
ServiceScan source-generated DI registration, Wolverine CQRS and typed results,
and Scalar API documentation. Preserve vertical slices and prefer compile-time
generation to runtime reflection. Retain EF Core/JIT while preparing for future
Native AOT; see the service conventions for generation and compatibility boundaries.

## Communication boundaries

Domain events (IDomainEvent) remain inside their owning service. Local handlers may
translate them into separate integration events (IIntegrationEvent). Cross-service
async messages use Wolverine/RabbitMQ; synchronous calls use gRPC. HTTP/REST is for
external ingress, including the customer/admin edge. Read [messaging](messaging.md)
for Wolverine EF collection, routing, durable handoffs and contract ownership.

A gateway can [proxy or aggregate](service-structure.md#following-a-request-through-a-service).
YARP forwards a single operation, including the service's Problem Details.
A backend for frontend (BFF) owns a separate FastEndpoints operation that
combines downstream results. Both consume public contracts and leave domain
decisions and persistence in the services.

## Nx project graph

@nx/dotnet infers each csproj and ProjectReference dependency; also register projects
in Teck.Cloud.slnx for IDE/SDK workflows. TypeScript packages use workspace:*
dependencies, per-project tsconfig files and tsconfig.lib.json for buildable libraries.
Run bun run sync after adding/changing project dependencies and commit the generated
TypeScript references. CI runs sync:check without mutating files. @nx/js/typescript
infers their build and typecheck tasks. Buildable library package exports must
point to compiled outputs (with matching declaration exports); source-only packages
may intentionally have typecheck but no build target. Verify inferred targets rather
than assuming that an empty nx run-many result built a package.

Keep `@nx/next` aligned with Nx. Select the mobile plugin and test runner
when the first mobile app is added.

Tag projects by scope, type and platform. Tags alone do not enforce boundaries;
add lint/analyzer/architecture enforcement with actual projects. Cross-process and
cross-language dependencies need explicit graph edges where inference cannot see
them: generated clients depend on contract producers; E2E projects depend on the
apps, gateways and services they exercise. Use project implicitDependencies for
those relationships. Target dependsOn schedules work but does not replace graph edges.

Validate both directions of affected selection: shared changes select consumers,
unrelated projects stay excluded. Root config inputs are conservative until narrower
analysis is demonstrated. Build contexts and deployment inputs also belong in the graph.

References:

- https://nx.dev/docs/kb/folder-structure
- https://nx.dev/docs/features/multi-language-support
- https://nx.dev/docs/technologies/dotnet/introduction

## Identity platform

The [identity foundation plan](identity-platform-plan.html) records the original
identity fixtures and their acceptance results. For current Commerce behavior,
see [web authentication](commerce-web.md) and the [edge contract](contracts/commerce/v1/edge-and-service-http.md).
Native package composition is documented in [Keycloak AuthServices](keycloak-authservices.md);
the shared lookup and scope contract is in [identity tenancy](identity-tenancy.md).

The customer and admin gateways exchange the caller's token and proxy the
approved HTTP operations to Orders. Only the services call the private
Commerce RPCs. kgateway handles infrastructure routing.
