# Database migrations

Run commands from the repository root with the SDK selected by `global.json`.
A service owns its business tables through one write DbContext. The read
context can point to a replica and never owns migrations. Wolverine manages
the PostgreSQL inbox, outbox, dead letters and coordination tables.

## Database logic exceptions

Keep business logic in C# and use EF Core mappings, LINQ and provider
translations for data access. Prefer reusable projections for read models.
EF-generated SQL and calls to built-in provider functions are ordinary EF use.

Before implementing a custom function, stored procedure, view (including a
materialized view), trigger or handwritten application SQL:

1. Record the requirement and the EF Core approach tried in the plan. Show
   the specific limitation with a reproducible example. For a performance
   claim, include measurements against the agreed target.
2. Get explicit approval from the human repository owner for that specific
   exception. Link the evidence and approval in the PR. An agent's plan
   approval or an EF mapping to a custom function does not authorize it.
   Reviewers must block the change if either is missing.
3. For an approved object, version its definition with the owning service in
   Git. Document application order, compatibility and rollback, and test
   installation and upgrades. Keep it separate from generated EF migrations.
   Approval never permits editing EF output or adding SQL to a migration.

This policy covers application data access. Wolverine still manages its own
storage, and database provisioning remains separate from business migrations.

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
They reject raw SQL operations in both directions of every migration.
The compiled migration IDs must match the migration and designer files in
`Database/Migrations` even if a change touches files outside that directory.

For migration changes the fast CI job compares the checkout to the target branch.
When adopting the clean baseline, CI verifies every source against EF.
Subsequent changes must leave existing migrations and designers untouched.
The [source check](../../tests/architecture/Commerce.ArchitectureTests/MigrationSourceTests.cs)
uses the EF provider to regenerate new operations, designers and the snapshot
offline and compares the C# source after normalizing line endings. Register each
new service write context in that check. Include upgrade and repeat-run
coverage for changed persistence behavior.

## Apply with the same service image

For a fresh database or a database already on the compatible approved baseline,
run the release Host once with `--migrate` before starting its ordinary replicas.
This migrator step is not an upgrade path for predecessor databases; populated
cutover remains held pending an approved, tested migration (see
[Existing databases and recovery](#existing-databases-and-recovery)).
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
for authorization or infer ownership from other schemas. Keep each complete
connection string scoped to its service. Keep the configured messaging schema
stable. Changing it can strand existing messages in the previous schema.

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

Orders and Licensing each start from a single EF-generated initial migration.
The normal `--migrate` step applies only to fresh databases or databases already
on the compatible approved EF baseline. Databases created with the earlier
pre-production history cannot upgrade in place, and populated cutover remains
held pending an approved, tested migration; do not run the normal migrator or a
reset against a populated predecessor database.

For local development or verified disposable preproduction databases whose
contents are no longer needed, create fresh Orders and Licensing databases with
the same scoped roles and run each service's migration job. Retire old disposable
databases only after confirming their contents are no longer needed. Never clear
EF history on a populated database. The reset does not affect Keycloak or web
authentication databases.

Restoring a predecessor backup restores its incompatible schema history and is
recovery of the predecessor system, not an upgrade to the approved baseline. Do
not treat a backup restore as a migration path or clear or rewrite EF history to
force compatibility.

EF and Wolverine commit separately. If either fails for a supported fresh or
compatible database, stop rollout, inspect the failure and rerun the migration
job after correction. Verify history, tenant data and queued messages. Restore
from a tested backup only as recovery; switching the runtime image alone cannot
undo schema or data changes.
