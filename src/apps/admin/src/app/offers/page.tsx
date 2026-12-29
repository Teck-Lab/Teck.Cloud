import { headers } from "next/headers";
import { type OrderSearchParams, readOffersQuery } from "@/server/commerce/query";
import { adminCommerce } from "@/server/commerce/runtime";
import { MESSAGES } from "@/server/commerce/types";
import { requireStaff } from "@/server/require-staff";
import { OffersView } from "./offers-view";

type OffersPageProps = {
  searchParams: Promise<OrderSearchParams>;
};

export default async function OffersPage({ searchParams }: OffersPageProps) {
  await requireStaff();
  const query = readOffersQuery(await searchParams);

  if (query.kind === "noTenant") {
    return <OffersView result={{ kind: "selectTenant" }} tenantInput="" />;
  }
  if (query.kind === "invalidTenant") {
    return (
      <OffersView
        result={{ kind: "invalidTenant", message: MESSAGES.invalidTenant }}
        tenantInput={query.attemptedTenantId}
      />
    );
  }

  const result = await adminCommerce().getCatalog(await headers(), {
    tenantId: query.tenantId,
  });
  return <OffersView result={result} tenantInput={query.tenantId} />;
}
