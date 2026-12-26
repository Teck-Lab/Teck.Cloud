# Orders Application

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout).
Keep Baskets, Catalog and Orders as separate capabilities. Use Wolverine for
commands, queries and integration events. Keep dependency contracts in `Ports/`,
query models in `ReadModels/` and projection logic in `Mapping/`. Customer license
confirmation may reread the same scoped order once under the commerce contract.
