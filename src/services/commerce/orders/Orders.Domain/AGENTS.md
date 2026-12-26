# Orders Domain

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout).
Change baskets and orders through their aggregate roots. Keep checkout,
placement, reconciliation and payment invariants independent of transports
and persistence. Put reusable values in `Common/` only when shared by aggregates.
