## Why

Business DDL was maintained by hand and the services duplicated a previous version of Wolverine's storage schema.

## What Changes

- Generate both services' write migrations with EF Core and verify model drift.
- Provision each message store through Wolverine only in the explicit migration process.
- Give each service a dedicated migrator and a restricted runtime login in the Aspire development and assembled test environments.

## Capabilities

### New Capabilities

- `commerce-migrations`: Separate business schema and durable messaging ownership.

## Impact

Orders and Licensing infrastructure, migration jobs, tests, CI and author guidance. No public API or broker contract change.
