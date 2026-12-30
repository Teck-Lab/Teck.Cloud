# Orders Application

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout).
Keep Baskets, Catalog and Orders as separate capabilities. Use Wolverine for
commands, queries and integration events. Keep dependency contracts in `Ports/`,
query models in `ReadModels/` and projection logic in `Mapping/`. Customer license
confirmation may reread the same scoped order once under the commerce contract.

Put deterministic input validation in a public sealed, stateless FluentValidation
validator beside the owning command or query. Validate shared external events in
the consuming capability's `EventHandlers/IntegrationEvents` area; do not duplicate
tenant authority, Domain invariants or transport binding rules. Follow
[validation boundaries](../../../../../docs/development/validation.md).
