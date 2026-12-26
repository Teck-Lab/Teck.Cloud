# Orders Infrastructure

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout).
Implement dependency calls in `Clients/Licensing/`, `Clients/Placement/` and
`Clients/Stripe/`. Keep generated RPC types out of Application. Maintain
`Database/Configurations/Read/` and `Write/` separately. Only OrdersWriteDbContext
owns migrations. Configure broker routes and the outbox in `Messaging/`.
