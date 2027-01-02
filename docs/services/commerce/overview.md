# Commerce

Storefront sends customer requests through the customer gateway. Admin uses the
admin gateway. Each web app owns its [login and session](web.md). Neither web app
reads the service databases.

## Follow a request

1. Find the operation in the [published API contracts](../../../contracts/commerce/README.md) and its audience prefix in the [edge topology](../../../contracts/commerce/http/v1/edge-topology.json).
2. Follow the YARP route to the [Orders FastEndpoints handler](../../../src/services/commerce/orders/Orders.Host/Http/).
   The proxy forwards the response, including Problem Details.
3. Check the endpoint's [Keycloak resource and scope](../../identity/keycloak-authservices.md),
   then follow the request to its application handler. Use the
   [service layout](../../architecture/service-structure.md) to locate the
   corresponding persistence code or outbound client.

Orders owns the basket, checkout and payment state. [Licensing](../../../src/services/commerce/licensing/Licensing.Host/AGENTS.md) owns license state and exposes no browser business routes.
Their [private RPCs and durable events](../../../contracts/commerce/README.md)
connect the two services. The gateways expose HTTP operations only.

For service-level tests, exercise the service directly. Use the
[assembled test lane](../../testing/strategy.md) for a journey that crosses the
web app, gateway and services.

## Orders product-family capture

The authoritative purchase identity is the Orders write database table
`orders."Orders"` (`ProductFamilyId`, nullable `character varying(64)`, no DB
default), projected through its read replica. New checkout writes capture the
family resolved by the catalog in the same order transaction. Historical reads
use the saved value first and never call the current catalog.

Legacy rows with a null family are unresolved unless a versioned
`CommerceOrders:ProductFamilyHistory` map selected at Orders composition proves
an exact `(OfferId, Tier)` match whose effective interval contains the persisted
`CreatedAt` (half-open `[EffectiveFrom, EffectiveTo)`) and whose matching entries
all agree on one family; each entry requires a nonblank source record. The
production map is **disabled by
default** because no authoritative production provenance record is currently
available for pre-capture orders; those rows keep their original offer facts and
omit `productFamilyId` until an owner-approved map is supplied. Fixtures may
inject a map only into their own disposable store (establishing the fixture's
`postgres-shared-monthly` / `shared` and `postgres-dedicated-monthly` /
`dedicated` evidence); it is never inferred from tier, offer-id shape, price,
currency, display name, current catalog or Stripe.

Rollout gates:

1. Run the ordinary Orders migrator only against a fresh Orders database or a
   database already on the compatible approved EF baseline; it is not an upgrade
   path for databases created with earlier pre-production history. The initial
   Orders schema includes the nullable family column without a default. Populated
   cutover remains held pending an approved, tested migration; do not clear EF
   history or reset populated databases, and do not treat restoring a predecessor
   backup as an upgrade. See the
   [database migration and recovery guide](../../development/database-migrations.md#existing-databases-and-recovery).
2. Let the independent Orders read replica replay the schema before serving the
   new read-model projection.
3. Applying the column is not the start of guaranteed capture. Before declaring
   capture active, remove all old checkout writer instances from write routing,
   drain their in-flight checkout transactions, and verify that no old writer can
   still commit. New writers capture family even during overlap; any order
   committed by an old writer remains a legacy null row governed by provenance.
4. Coordinate Orders, both gateways, Storefront and Admin so the new response
   fields and staff catalog route are consumed only after the owning service is
   ready.

Rollback gates:

- Revert UI and edge exposure first, then mark capture inactive before
  re-admitting an old checkout writer.
- Retain the family column, saved families and the current compatible migrator.
  Wolverine manages message storage independently of EF history. Preserve
  both stores and avoid rolling back live DDL or rewriting transactions.
- If migration fails, roll forward and repeat the writer-drain gate on redeploy.
  Old-writer orders made before activation or during rollback remain legacy null
  rows and follow the same provenance rule.

### Catalog configuration readiness

Prepare configuration before deploying Orders with strict catalog validation.
Every `CommerceOrders:Catalog:Offers:<index>` entry must configure an explicit,
valid `ProductFamilyId` and a valid base `AmountMinor`, as must each configured
add-on's `AmountMinor`. Prices are positive minor-unit integers no greater than
`9007199254740991`. `CommerceOrders:Catalog:Currency` must contain three
uppercase ASCII letters when supplied; omission retains the `USD` default. A
missing or malformed family fails startup instead of defaulting to `postgresql`.
Non-numeric or out-of-64-bit-range amounts fail startup with a safe key and
reason; prices beyond the documented money bound fail startup as well. Blank offer
or add-on identifiers, names or tier, and malformed add-on members, fail startup
rather than disappearing beside valid offers. An offer with a nonblank but
unrecognized `Tier` is skipped rather than preventing startup, so valid offers,
unsupported-option selection, unrelated order reads and same-key replay remain
available. Orders builds one immutable typed catalog snapshot through its
singleton factory and resolves that same instance before ordinary readiness;
customer catalog reads, checkout pricing and the staff catalog query consume it
while evaluating tenant placement eligibility at request time. Staff response
limits are enforced only by the Application admin catalog query, never by customer
selection.

The local AppHost and Commerce fixtures already configure `postgresql`. Before
strict rollout, the Orders and deployment configuration owners must supply a
redacted inventory of each deployed catalog source and its offers and validity,
or confirm that no Orders instances are deployed. Prepare every owning source
with its authoritative family and verify unchanged offer IDs, amounts, currency
and tenant eligibility on the current compatible Orders binary. Do not enable
strict startup on a deployment whose configuration remains unknown or
unprepared.

For rollback, revert the strict Orders binary and retain the explicit catalog
configuration; the compatible binary accepts prepared explicit families. This
change requires no schema migration, backfill or inference of historical
product families.
