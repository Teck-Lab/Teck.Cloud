# Generate a .NET service or feature

Run these commands from the repository root with the pinned SDK and Bun dependencies
installed. The wrapper installs the four native templates from this checkout in a
temporary CLI home. Switching branches picks up the branch's templates.

## Stateful service

```sh
bun run generate:service --name Inventory --domain commerce --dry-run
bun run generate:service --name Inventory --domain commerce
```

This creates `src/services/commerce/inventory/` with Domain, Application,
Infrastructure and Host, plus unit, integration and architecture suites under
`tests/`. It adds the projects to `Teck.Cloud.slnx`, syncs Nx, verifies the
[layout](../architecture/service-structure.md), restores and builds. Review and
commit the generated lockfiles. The service prefix must be unique across domains.

The starter aggregate `InventoryItem` and its read projection demonstrate tenant
ownership and separate EF mappings. Replace the example with the approved model,
update the generated instructions and tests, and create migrations from the
write context only. Use separate designs for gateways, Keycloak and stateless workers.

## Container images

The generated Host includes its own `Dockerfile`, `Dockerfile.dockerignore` and
`project.json`. Build from the repository root so the SDK can restore the locked
project graph and compile shared code. Sign into `dhi.io` with pull access first.

The SDK stage caches locked restore as a layer before copying application
source. Keep NuGet package files in that layer so concurrent builds have
isolated writes and `publish --no-restore` can reuse the restored graph.
Only the published output is copied into the runtime stages.

```sh
bun run nx run Inventory.Host:container:build
bun run nx run Orders.Host:container:build
```

Nx and security scans always build the `prod` target. Docker is the default.
Set `ASPIRE_CONTAINER_RUNTIME=podman` to use Podman. The local image tag uses the
service directory name, for example `localhost/teck/orders:local`.

For direct Docker builds, omitting `--target` selects production. Use a separate
tag for the optional development runtime.

```sh
docker build -f src/services/commerce/orders/Orders.Host/Dockerfile -t localhost/teck/orders:local .
docker build -f src/services/commerce/orders/Orders.Host/Dockerfile --target dev -t localhost/teck/orders:dev .
```

Both stages run the same Release publish as UID/GID 65532. Each pins its own
ASP.NET Core image digest. The dev target adds runtime troubleshooting tools.
It does not change ASP.NET Core's environment or enable development settings.
Keep configuration and secrets outside the image.

The SDK runs on the builder's platform. The publish contains portable IL and
uses the target image's `dotnet` host. Both pinned runtimes use Debian 13
(glibc). Docker selects the target architecture. A musl runtime would require
a different base image and validation of native dependencies. The committed
NuGet locks are platform-neutral, so keep restore and publish RID-independent.

Project files and lockfiles are copied before source files so source edits
can reuse the restore layer. When adding a project reference, include its
project file and lockfile in that layer. Keep the source copies and context
allowlist in sync. Building a local candidate does not publish or deploy it.

## Vertical slices

```sh
bun run generate:endpoint --name CreateProduct --service Inventory --capability Products --method POST --version 1 --resource products --scope create
bun run generate:endpoint --name GetProduct --service Inventory --capability Products --method GET --resource products --scope read
bun run generate:command --name ArchiveProduct --service Inventory --capability Products
bun run generate:query --name FindProduct --service Inventory --capability Products
```

- An endpoint includes its application slice. GET creates a query. POST, PUT, PATCH
  and DELETE create commands. Use the other two commands for standalone use cases.
  The generated Application slice owns deterministic validation; keep Host
  validators only for transport checks that binding cannot express.
- Supply PascalCase names and a lowercase domain. The wrapper resolves the owning
  service from its projects. It refuses to overwrite an existing destination.
  Add `--dry-run` to preview file changes. A failed build leaves files for diagnosis.
- For an existing service or a renamed model, pass `--model` with the fully qualified
  type of the aggregate (command) or read model (query). Adapt the generated Guid
  key, result, route, validation, version and HTTP success response to the contract.
  For a new release, update the host's published `AddServiceApi` release groups too.
- Generated endpoints keep transport binding and verbs but do not generate a
  mandatory Host validator. Deterministic input rules live in the generated
  Application validator beside the command or query; add a Host validator only
  for a transport shape that binding cannot express. Generated endpoints carry
  `PublicOperationMetadata.Instance`, and generated hosts opt into the shared
  public problem pipeline with `SampleServicePublicProblemContract` so
  Application validation failures return `400 invalid_request`. Extend that
  contract when adding service-specific error codes. For an existing service,
  install the shared public-problem pipeline and update its contract to support
  the generated validation field names before adding the metadata; metadata
  alone does not install translation. Generated `ServiceArchitectureTests`
  declares `ExternalEventConsumerNamespace` for services that consume shared
  external events. Follow [validation boundaries](validation.md).
- Generated handlers deliberately return `Error.Failure` until implemented.
  Check actor ownership and use the validated tenant. Replace any
  `replace-resource` and `replace-scope` placeholders and provision matching
  [Keycloak permissions](../identity/keycloak-authservices.md). Test both grant and denial.
  Add real persistence and dependency tests alongside the feature.

## Host configuration

Supply `ConnectionStrings:InventoryWrite`, optional `ConnectionStrings:InventoryRead`,
`ConnectionStrings:redis` (Sentinel), `ConnectionStrings:rabbitmq` and the
`Identity` settings `ServerUrl`, `Realm`, `Audience`, `TenantReaderSecret` through
trusted configuration. Use the generated service's actual name in connection keys.
Keep the service on private ingress. Wire Aspire, migrations, gateway routes and
broker destinations explicitly for the approved feature.

Generated `Application/DependencyInjection.cs` and
`Infrastructure/DependencyInjection.cs` use ServiceScan.SourceGenerator with
explicit assembly/type filters; the Host calls both entry points. Keep
configured options, contexts, explicitly routed repositories, factories,
decorators and provider wiring explicit. After changing handlers or dependencies
in a newly generated service, run the build-only Wolverine generator with the
host settings supplied, then rebuild the normal host. Review the generated files
and the codegen lockfile.

```sh
dotnet run --project src/services/commerce/inventory/Inventory.Host -p:GenerateHandlers=true -- codegen write
dotnet build src/services/commerce/inventory/Inventory.Host
```

Existing services keep their own generation commands. The generated runtime
uses static handlers. The generator build rejects publication.

## Native .NET CLI

For direct use, install the entire folder so the endpoint template can reuse
the command and query sources. Use `--output .` at the repository root.
Native generation writes source only. Perform solution registration, Nx sync,
restore, build and layout checks separately.

```sh
dotnet new install ./templates
dotnet new teck-service --name Inventory --domain commerce --output .
dotnet new teck-endpoint --name CreateProduct --domain commerce --service Inventory --capability Products --method POST --api-version 1 --resource products --scope=create --output .
dotnet new teck-command --help
dotnet new teck-query --help
```

Supply the correct domain explicitly for native slice commands. The native
version switch is `--api-version`. Use `--scope=create` to keep the value
distinct from the CLI's `create` subcommand.

## Verification

Run `bun run verify:templates`. The smoke test creates a temporary service,
builds it before adding HTTP, generates GET, POST, PUT, PATCH and DELETE endpoint
shapes plus standalone handlers, checks the layout, Application validators and
absence of mandatory Host validators, restores in locked mode, builds Release
and runs all three test suites. The generated integration test exercises
invalid and valid static dispatch and all five verb mappings through the real
host composition; it needs no live database or broker. The persistence test
verifies connection selection without opening a database. The generated host and
integration tests also resolve the ServiceScan-registered Application helper and
Infrastructure store through the real composition, checking singleton reuse and
scoped separation without substituting registrations. Live SQL, messaging and
authorization require [service integration tests](../testing/strategy.md).
