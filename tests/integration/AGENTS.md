# Service integration tests

Read [test tooling](../../docs/testing/tooling.md). For storage/messages read the
relevant [shared runtime](../../docs/shared-kernel/runtime.md) and
[messaging](../../docs/architecture/messaging.md) contracts.

- Keep each app integration suite focused on its owning app and the real
  Testcontainers dependencies needed for the claim; never boot Aspire in this lane.
  Use WebApplicationFactory (or the existing FastEndpoints.Testing fixture) for
  external HTTP and Kestrel when real HTTP/2, gRPC or TLS behavior matters.
- Test YARP forwarding against a controlled Orders upstream in each gateway
  suite. Reserve the existing [Commerce integration suite](Commerce.IntegrationTests/)
  for cross-host contracts. Keep browser journeys in Aspire E2E.
- Verify committed database effects through fresh contexts/connections. Do not
  substitute EF InMemory or mocked repositories for relational/transaction proof.
- Exercise real Wolverine/RabbitMQ for delivery, rollback, retry and inbox/outbox
  claims. Include duplicate/replay and interrupted-delivery cases for durable
  workflows.
- Test actual authorization and tenant scope at the owning boundary. For denied
  access, assert no protected data access or mutation, not just status. Prove
  read-only credentials, primary-only migrations and cross-tenant isolation
  where relevant. A physical placement standby is not a service read replica;
  follow the [independent read and authority proofs](../../docs/testing/strategy.md#independent-reads-and-current-authority).
- Use the framework fixture lifecycle for async setup and teardown. Start
  dependencies before the host, bound readiness and dispose only owned resources.
  Shared fixtures need isolated data, tenant and correlation identities.
- Standalone Redis is allowed for focused adapter tests; Sentinel topology/failover
  is verified in Aspire E2E. State any substituted boundary explicitly.
- Keep fixture-only host code under tests/fixtures; do not introduce test shortcuts
  into production registration or disable real guards to make tests pass.
