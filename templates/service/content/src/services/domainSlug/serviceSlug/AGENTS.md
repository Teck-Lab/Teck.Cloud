# SampleService

Use the repository's `docs/architecture/service-structure.md`. This is a stateful service under `src/services/domainSlug/serviceSlug`.

- Adapt the tenant-owned SampleServiceItem to the approved model before shipping.
- Keep the Dockerfile in SampleService.Host and build the production image from the repository root with `bun run nx run SampleService.Host:container:build`.
- Run affected SampleService.UnitTests and SampleService.IntegrationTests locally. Check CI for SampleService.Architecture.UnitTests. Add behavior and real dependency tests with each feature.
- Follow `docs/development/validation.md`: deterministic input rules live in Application validators beside commands/queries or consuming event handlers; Host validators are optional and transport-only. The generated host opts into the shared public problem pipeline with `SampleServicePublicProblemContract` for validation translation; extend it for service-specific codes and set `ExternalEventConsumerNamespace` in the generated architecture test when consuming shared external events.
- Application helpers and Infrastructure stores use ServiceScan.SourceGenerator through the layer `DependencyInjection.cs` entry points called by `SampleServiceHost`; keep contexts, configured options, explicit factories, decorators and provider wiring manual, and never generate endpoints, validators or Wolverine handlers.
- Review generated handlers for `Unimplemented`, replace placeholder resource/scope values, and regenerate static Wolverine handlers as described in `docs/development/service-templates.md`.
