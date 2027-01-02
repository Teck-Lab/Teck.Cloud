# Licensing Infrastructure

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout).

- `LicensingWriteDbContext` is the Wolverine EF transaction/outbox owner;
  `LicensingReadDbContext` is untracked and save-guarded. Both apply the shared
  tenant filter. Map query projections under `Database/Configurations/Read/`
  and aggregates, concurrency fences and indexes under `Database/Configurations/Write/`.
  Register broker routes in `Messaging/`.
- PostgreSQL schema `licensing` owns `license_generations` (unique binding, current
  desired generation, last license revision, concurrency fence) and `license_grants`
  (unique binding + desired generation, state, exact signed document). Migrations
  live in `Database/Migrations` and target the write context. Messaging uses schema
  `licensing_messages`; do not add a custom outbox.
- `StandardLicenseDocumentService` is the only `Standard.Licensing` adapter. It
  validates the active private key and public ring at construction, signs a complete
  binding/tier/add-on/expiry/revision/key-id claim set, and verifies signature and
  claims before returning them. Malformed, unknown-key and invalid-signature input
  never throws caller-visible details.
- `LicensingKeyRingOptions` reads managed-secret configuration; only the active key
  may carry private material. Startup fails closed without usable active material.
- `Clients/Orders/OrdersEntitlementClient` uses the managed Orders gRPC client and shared workload
  credentials/tenant metadata. Every non-OK result is unavailable, never an implied
  eligibility.
- See [shared runtime](../../../../../docs/shared-kernel/runtime.md),
  [persistence](../../../../../docs/architecture/specifications.md) and
  [multi-tenancy](../../../../../docs/architecture/multi-tenancy.md).

Follow [database migrations](../../../../../docs/development/database-migrations.md).
Scaffold from the write context. Never edit EF output or add migration SQL.
Wolverine provisions its storage during `--migrate`. Keep DDL out of normal startup.
