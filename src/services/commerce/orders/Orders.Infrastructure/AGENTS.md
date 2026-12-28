# Orders Infrastructure

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout).
Implement dependency calls in `Clients/Licensing/`, `Clients/Placement/` and
`Clients/Stripe/`. Keep generated RPC types out of Application. Maintain
`Database/Configurations/Read/` and `Write/` separately. Only OrdersWriteDbContext
owns migrations. Configure broker routes and the outbox in `Messaging/`.

Follow [database migrations](../../../../../docs/development/database-migrations.md).
Scaffold EF changes from the write context. Let Wolverine provision its own
storage during `--migrate`. Keep DDL out of normal startup.
