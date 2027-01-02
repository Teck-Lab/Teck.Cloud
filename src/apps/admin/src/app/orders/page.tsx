import { headers } from "next/headers";
import {
  type OrderSearchParams,
  readOrderLookupQuery,
  readOrdersQuery,
  readOrganizationSearchQuery,
} from "@/server/commerce/query";
import { adminCommerce } from "@/server/commerce/runtime";
import { MESSAGES, type OrdersLoadResult } from "@/server/commerce/types";
import { requireStaff } from "@/server/require-staff";
import { DiscoveryView } from "./discovery-view";
import { OrdersView } from "./orders-view";

type OrdersPageProps = {
  searchParams: Promise<OrderSearchParams>;
};

function rejectedCursorResult(tenantId: string): OrdersLoadResult {
  return {
    kind: "cursorRejected",
    message: MESSAGES.rejectedCursor,
    firstPageHref: `/orders?tenantId=${encodeURIComponent(tenantId)}`,
  };
}

export default async function OrdersPage({ searchParams }: OrdersPageProps) {
  await requireStaff();
  const params = await searchParams;

  if (params.tenantId !== undefined) {
    const query = readOrdersQuery(params);

    if (query.kind === "noTenant") {
      return <OrdersView result={{ kind: "selectTenant" }} tenantInput="" />;
    }
    if (query.kind === "invalidTenant") {
      return (
        <OrdersView
          result={{ kind: "invalidTenant", message: MESSAGES.invalidTenant }}
          tenantInput={query.attemptedTenantId}
        />
      );
    }
    if (query.kind === "rejectedCursor") {
      return (
        <OrdersView result={rejectedCursorResult(query.tenantId)} tenantInput={query.tenantId} />
      );
    }

    const result = await adminCommerce().listOrders(await headers(), {
      tenantId: query.tenantId,
      cursor: query.cursor,
    });
    return <OrdersView result={result} tenantInput={query.tenantId} />;
  }

  if (params.orderId !== undefined) {
    const query = readOrderLookupQuery(params);
    if (query.kind === "invalid") {
      return (
        <DiscoveryView
          lookup={{ kind: "invalid", message: query.message }}
          lookupInput={query.attemptedOrderId}
        />
      );
    }
    if (query.kind === "lookup") {
      const result = await adminCommerce().lookupOrder(await headers(), {
        orderId: query.orderId,
      });
      return <DiscoveryView lookup={result} lookupInput={query.orderId} />;
    }
  }

  if (params.name !== undefined) {
    const query = readOrganizationSearchQuery(params);
    if (query.kind === "invalid") {
      return (
        <DiscoveryView
          search={{ kind: "invalid", message: query.message }}
          searchInput={query.attemptedName}
        />
      );
    }
    if (query.kind === "cursorRejected") {
      return (
        <DiscoveryView
          search={{
            kind: "cursorRejected",
            message: MESSAGES.rejectedCursor,
            firstPageHref: query.firstPageHref,
          }}
          searchInput={query.name}
        />
      );
    }
    if (query.kind === "search") {
      const result = await adminCommerce().searchOrganizations(await headers(), {
        name: query.name,
        cursor: query.cursor,
      });
      return <DiscoveryView search={result} searchInput={query.name} />;
    }
  }

  return <DiscoveryView />;
}
