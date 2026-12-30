# Orders Infrastructure

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout).
Implement dependency calls in `Clients/Licensing/`, `Clients/Placement/` and
`Clients/Stripe/`. Keep generated RPC types out of Application. Maintain
`Database/Configurations/Read/` and `Write/` separately. Only OrdersWriteDbContext
owns migrations. Configure broker routes and the outbox in `Messaging/`, including
durable inbox and explicit Wolverine dead-letter storage for the license-state
listener. Keep retry/permanent failure classification in the Application-owned
handler policy registered by Host; do not catch broad `InvalidOperationException`
or duplicate tenant authority in Infrastructure.

Follow [database migrations](../../../../../docs/development/database-migrations.md).
Scaffold EF changes from the write context. Let Wolverine provision its own
storage during `--migrate`. Keep DDL out of normal startup.
