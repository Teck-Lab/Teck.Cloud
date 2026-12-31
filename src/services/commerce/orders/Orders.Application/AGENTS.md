# Orders Application

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout)
and the generated registration rules in
[service structure](../../../../../docs/architecture/service-structure.md#registration-and-source-generation).
Conventional application helpers such as `CatalogService`,
`OrderProductFamilyHistory` and `CommerceLicenseResolver` are registered by
ServiceScan-generated methods invoked from `AddOrdersApplication`; keep explicit
configuration/factories and all Wolverine/FastEndpoints handlers and validators
out of that generator.
Keep Baskets, Catalog and Orders as separate capabilities. Use Wolverine for
commands, queries and integration events. Keep dependency contracts in `Ports/`,
query models in `ReadModels/` and projection logic in `Mapping/`. Customer license
confirmation may reread the same scoped order once under the commerce contract.

Put deterministic input validation in a public sealed, stateless FluentValidation
validator beside the owning command or query. Validate shared external events in
the consuming capability's `EventHandlers/IntegrationEvents` area; do not duplicate
tenant authority, Domain invariants or transport binding rules. Follow
[validation boundaries](../../../../../docs/development/validation.md).
