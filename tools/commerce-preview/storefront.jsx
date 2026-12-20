"use client";
import { BasketEditor } from "@/components/basket-editor";

const money = (amountMinor) => ({ amountMinor, currency: "USD" });
const catalog = [
  {
    offerId: "postgres-shared-monthly",
    tier: "shared",
    displayName: "PostgreSQL shared monthly",
    basePrice: money(1000),
    addOns: [],
  },
  {
    offerId: "postgres-dedicated-monthly",
    tier: "dedicated",
    displayName: "PostgreSQL dedicated monthly",
    basePrice: money(3000),
    addOns: [{ code: "replicaReadAccess", displayName: "Read replica access", price: money(500) }],
  },
];
async function save({ selection, expectedRevision }) {
  const offer = catalog.find((row) => row.offerId === selection?.offerId);
  const total = offer
    ? money(
        offer.basePrice.amountMinor +
          offer.addOns.reduce(
            (sum, addon) =>
              sum + (selection.addOnCodes.includes(addon.code) ? addon.price.amountMinor : 0),
            0,
          ),
      )
    : null;
  return { status: 200, basket: { selection, total, revision: expectedRevision + 1 } };
}
export default function Sample() {
  return (
    <main className="mx-auto max-w-6xl p-6">
      <p>Storefront preview · sample data · changes reset on refresh</p>
      <h1 className="my-4 text-2xl font-semibold">Database plans</h1>
      <BasketEditor
        catalog={catalog}
        basket={{ selection: null, revision: 0, total: null }}
        scope="sample"
        save={save}
        refreshHref="/"
      />
    </main>
  );
}
