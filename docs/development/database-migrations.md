# Database migrations

Run commands from the repository root with the SDK selected by `global.json`.
A service owns its business tables through one write DbContext. The read
context can point to a replica and never owns migrations. Wolverine manages
the PostgreSQL inbox, outbox, dead letters and coordination tables.

## Scaffold a business schema change

1. Change the domain model and its Infrastructure write mappings. Update any
   affected read mappings separately. These rules take precedence over generic
   skill advice, including `efcore-patterns`, plans and past examples.
2. Restore the pinned tool and scaffold with the service Infrastructure project
   as both the migrations and startup project. The design-time factories build
   the model without database credentials, a broker or a running AppHost.
   Choose the command for the service and replace the example migration name.

```sh
dotnet tool restore
dotnet ef migrations add AddOrderReference --project src/services/commerce/orders/Orders.Infrastructure --context OrdersWriteDbContext --output-dir Database/Migrations
dotnet ef migrations add AddLicenseReference --project src/services/commerce/licensing/Licensing.Infrastructure --context LicensingWriteDbContext --output-dir Database/Migrations
```

3. Review the generated operations and SQL. Check index names, constraints,
   defaults, lengths, conversions, tenant keys and any possible loss of data.
   Commit the timestamped migration, its matching `.Designer.cs` and the
   updated `*WriteDbContextModelSnapshot.cs` exactly as generated. Never edit
   any of these files by hand, including `Up` and `Down`, format them, add
   custom SQL or resolve conflicts in the generated code. For an unapplied,
   unpublished migration, use `dotnet ef migrations remove` with the same project
   and context, correct the model and scaffold again. Preserve existing history.
   If EF cannot express a change, stop and raise the requirement for redesign.
   Data repairs, grants and database functions do not belong in EF migrations.
4. Verify the snapshot and test the upgrade on disposable PostgreSQL. For example,
   run these checks for Orders, or substitute the Licensing project and context.

```sh
dotnet ef migrations script --idempotent --project src/services/commerce/orders/Orders.Infrastructure --context OrdersWriteDbContext
dotnet ef migrations has-pending-model-changes --project src/services/commerce/orders/Orders.Infrastructure --context OrdersWriteDbContext
dotnet test --project tests/architecture/Commerce.ArchitectureTests
```

The [architecture checks](../../tests/architecture/Commerce.ArchitectureTests/MigrationTests.cs)
run in affected CI. They require a snapshot pointing to the latest ID, model metadata for every migration,
no pending model changes and no Wolverine tables in EF target models.
The compiled migration IDs must match the migration and designer files in
`Database/Migrations` even if a change touches files outside that directory.

For migration changes the fast CI job compares the checkout to the target branch.
Existing migrations and designers are immutable, including legacy data repairs.
The [source check](../../tests/architecture/Commerce.ArchitectureTests/MigrationSourceTests.cs)
rejects custom SQL operations in either direction and uses the EF provider
to regenerate new operations, designers and the snapshot
offline and compares the C# source after normalizing line endings. Register each
new service write context in that check. Include upgrade and repeat-run
coverage for changed persistence behavior.

## Apply with the same service image

Run the release Host once with `--migrate` before starting its ordinary replicas.
Supply only the named primary connection through the deployment secret store.
Aspire generates separate PostgreSQL logins for each Commerce service. Use
equivalent roles in each deployment. Only inject the migrator's connection into
the migration job. Give running replicas the runtime login and use a separate
read connection where configured.

| Service   | Database  | Runtime        | Migration job      |
| --------- | --------- | -------------- | ------------------ |
| Orders    | orders    | orders_user    | orders_migrator    |
| Licensing | licensing | licensing_user | licensing_migrator |

Revoke public database access and grant each pair access only to its own
database. The migrator owns the database and creates or alters tables. Configure
default privileges as that owner in the business and messaging schemas so the
runtime can read and write future tables and use their sequences. Keep schema
creation, table ownership and EF history writes out of runtime privileges.
PostgreSQL enforces access. The Host does not maintain a list of migration IDs
for authorization. Keep each complete connection string scoped to its service.

| Service   | Primary configuration               | Messaging schema                                                            |
| --------- | ----------------------------------- | --------------------------------------------------------------------------- |
| Orders    | `ConnectionStrings__orders`         | `orders_messaging` or the same `CommerceOrders__MessagingSchema` as runtime |
| Licensing | `ConnectionStrings__LicensingWrite` | `licensing_messages`                                                        |

For a disposable local primary with the matching connection already set, use
one of the following commands.

```sh
dotnet run -c Release --project src/services/commerce/orders/Orders.Host -- --migrate
dotnet run -c Release --project src/services/commerce/licensing/Licensing.Host -- --migrate
```

The process holds the service lock, applies EF migrations and explicitly runs
[JasperFx resource setup](https://wolverinefx.net/guide/durability/managing)
on a host with only Wolverine's PostgreSQL store registered for provisioning.
No HTTP server, broker listeners or background workers start. Ordinary startup
keeps automatic schema creation disabled. Do not substitute `dotnet ef database update`
for this deployment step. It covers only the business schema.

## Existing databases and recovery

The transition from the hand-written migrations preserves their business IDs
and checkout data repairs. Earlier messaging compatibility entries may remain
in history. No new messaging entry is written. The generated Orders migration
`AlignOrdersWriteModel` renames existing indexes, adds the audit foreign-key
index and applies the configured string limits to legacy text columns. Review
the generated SQL and check existing values against those limits before rollout.
Allow for PostgreSQL table locks. If a value is too long, the migration fails
and rolls back. Resolve the data with its owner before retrying. Never silently
truncate data, drop the database or rewrite migration history.

EF and Wolverine commit separately. If either fails, stop rollout, inspect
the failure and rerun the migration job after correction. Verify history,
tenant data and queued messages. Restore from a tested backup if necessary.
Switching the runtime image alone cannot undo schema or data changes.
