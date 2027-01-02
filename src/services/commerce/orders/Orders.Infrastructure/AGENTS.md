# Orders Infrastructure

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout)
and the generated registration rules in
[service structure](../../../../../docs/architecture/service-structure.md#registration-and-source-generation).
`AddOrdersInfrastructure` invokes generated registrations for conventional ports
and stores; keep connection-specific write/read contexts, the Npgsql data source,
repositories with an explicitly chosen context (including primary entitlement
reads), configured factories and hosted/provider wiring manual for a stated reason.
Implement dependency calls in `Clients/Licensing/`, `Clients/Placement/` and
`Clients/Stripe/`. Keep generated RPC types out of Application. Maintain
`Database/Configurations/Read/` and `Write/` separately. Only OrdersWriteDbContext
owns migrations. Configure broker routes and the outbox in `Messaging/`, including
durable inbox and explicit Wolverine dead-letter storage for the license-state
listener. Keep retry/permanent failure classification in the Application-owned
handler policy registered by Host; do not catch broad `InvalidOperationException`
or duplicate tenant authority in Infrastructure.

Follow [database migrations](../../../../../docs/development/database-migrations.md).
Scaffold from the write context. Never edit EF output or add migration SQL.
Wolverine provisions its storage during `--migrate`. Keep DDL out of normal startup.
