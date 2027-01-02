import { headers } from "next/headers";
import { type OrderSearchParams, readReturnHref } from "@/server/commerce/query";
import { adminCommerce } from "@/server/commerce/runtime";
import { MESSAGES } from "@/server/commerce/types";
import { isUuid } from "@/server/commerce/validate";
import { requireStaff } from "@/server/require-staff";
import { decideOrderAction, recordPlacementEvidenceAction } from "./actions";
import { OrderDetailView } from "./order-detail-view";

type OrderDetailPageProps = {
  params: Promise<{ tenantId: string; orderId: string }>;
  searchParams: Promise<OrderSearchParams>;
};

const actions = {
  decide: decideOrderAction,
  recordEvidence: recordPlacementEvidenceAction,
};

export default async function OrderDetailPage({ params, searchParams }: OrderDetailPageProps) {
  await requireStaff();
  const [{ tenantId, orderId }, search] = await Promise.all([params, searchParams]);
  const returnHref = readReturnHref(search);

  if (!isUuid(tenantId) || !isUuid(orderId)) {
    return (
      <OrderDetailView
        result={{ kind: "invalid", message: MESSAGES.invalidOrder }}
        actions={actions}
        returnHref={returnHref}
      />
    );
  }

  const result = await adminCommerce().getOrder(await headers(), {
    tenantId,
    orderId,
  });
  return <OrderDetailView result={result} actions={actions} returnHref={returnHref} />;
}
