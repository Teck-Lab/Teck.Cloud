# Architecture tests

Read [architecture](../../docs/architecture/overview.md) and, for service boundaries,
[service structure](../../docs/architecture/service-structure.md).

- Use the existing ArchUnitNET/xUnit setup against actual compiled projects.
  Reuse Teck.Cloud.ArchitectureRules and call SharedArchitectureRules.AssertAll
  from each concrete service architecture suite.
- Preserve Core -> no Persistence/Infrastructure and Persistence -> no
  Infrastructure. Add service-specific reference, slice and handler rules with
  actual service projects, not empty scaffolding.
- Enforce query/write dependency separation and service contract ownership without
  banning legitimate Host-to-Domain composition documented in the service baseline.
- Reconcile legacy rules with the selected structure; do not copy contradictory
  tests and then weaken them to pass.
- Prove a rule detects its prohibited dependency with focused fixtures when adding
  a new enforcement mechanism. Tags and prose alone do not enforce architecture.
- Include the shared gateway library in dependency checks. Check HTTP slices,
  validators, generated serialization metadata, gRPC adapter placement and
  read/write mapping separation against compiled types. Verify actual YARP
  status, headers and body forwarding in the gateway integration suites.
- Runtime authorization, SQL permissions, tenant isolation and outbox atomicity
  still require integration evidence.
