# Commerce Orders

Follow the [service layout](../../../../docs/architecture/service-structure.md#layout) and
[commerce contract](../../../../contracts/commerce/README.md).
Orders owns baskets, catalog offers, checkout, payment, placement and entitlement
eligibility. Licensing owns signed license documents.

- [Domain](Orders.Domain/AGENTS.md) owns invariants.
- [Application](Orders.Application/AGENTS.md) coordinates the use cases.
- [Infrastructure](Orders.Infrastructure/AGENTS.md) implements storage and outbound calls.
- [Host](Orders.Host/AGENTS.md) receives requests and runs workers.

Follow [validation boundaries](../../../../docs/development/validation.md):
deterministic input rules live beside Orders Application commands, queries and
external event consumer code; Host validators retain only transport shape and
map failures through the Orders public problem contract. Keep tenant authority
in middleware and Domain invariants in Domain aggregates.

For Commerce Admin, Keycloak authorizes each operation at the endpoint.
Read access covers active customer organizations. Do not introduce staff
assignment tables, local permission checks or organization caps. Keep
customer membership checks, tenant-scoped persistence and action audits.
Orders and Licensing must never read or write each other's databases.

Check CI for `tests/architecture/Commerce.ArchitectureTests` on service boundaries.
Run `tests/integration/Orders.IntegrationTests` for the Orders host. Use
`tests/integration/Commerce.IntegrationTests` for cross-service behavior.
