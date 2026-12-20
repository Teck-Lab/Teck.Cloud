import { OrdersView } from "@/app/orders/orders-view";

const tenantId = "00000000-0000-4000-8000-000000000001";
const result = {
  kind: "ok",
  tenantId,
  cursor: null,
  nextCursor: null,
  scope: "sample",
  baseHref: "/",
  items: ["shared", "dedicated"].map((tier, i) => ({
    orderId: `00000000-0000-4000-8000-00000000000${i + 2}`,
    tier,
    status: i ? "pendingPayment" : "pendingApproval",
    total: { amountMinor: i ? 3000 : 1000, currency: "USD" },
    addOnCodes: [],
    revision: 1,
  })),
};
export default function Sample() {
  return (
    <main className="mx-auto max-w-6xl p-6">
      <p className="mb-4">Admin preview · sample orders · no live actions</p>
      <OrdersView result={result} tenantInput={tenantId} />
    </main>
  );
}
