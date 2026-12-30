import { MAX_CURSOR_LENGTH, UUID_PATTERN } from "./types";

export type OrderSearchParams = Record<string, string | string[] | undefined>;

type TenantQuery =
  | { kind: "noTenant" }
  | { kind: "invalidTenant"; attemptedTenantId: string }
  | { kind: "ok"; tenantId: string };

export type OffersQuery = TenantQuery;

export type OrdersQuery =
  | { kind: "noTenant" }
  | { kind: "invalidTenant"; attemptedTenantId: string }
  | { kind: "rejectedCursor"; tenantId: string; attemptedCursor: string }
  | { kind: "ok"; tenantId: string; cursor: string | null };

function singleValue(value: string | string[] | undefined): string | null | undefined {
  if (value === undefined) return undefined;
  return typeof value === "string" ? value : null;
}

/**
 * Reads the tenant only from the current request URL. A missing tenant
 * deliberately discards any unrelated parameters so a new selection always
 * starts cleanly.
 */
function readTenantQuery(params: OrderSearchParams): TenantQuery {
  const tenant = singleValue(params.tenantId);
  if (tenant === undefined || tenant === "") return { kind: "noTenant" };
  if (tenant === null || !UUID_PATTERN.test(tenant)) {
    return { kind: "invalidTenant", attemptedTenantId: tenant ?? "" };
  }
  return { kind: "ok", tenantId: tenant };
}

export function readOrdersQuery(params: OrderSearchParams): OrdersQuery {
  const tenant = readTenantQuery(params);
  if (tenant.kind !== "ok") return tenant;

  const cursor = singleValue(params.cursor);
  if (cursor === undefined || cursor === "") {
    return { kind: "ok", tenantId: tenant.tenantId, cursor: null };
  }
  if (cursor === null || cursor.length > MAX_CURSOR_LENGTH) {
    return { kind: "rejectedCursor", tenantId: tenant.tenantId, attemptedCursor: "" };
  }
  return { kind: "ok", tenantId: tenant.tenantId, cursor };
}

export function readOffersQuery(params: OrderSearchParams): OffersQuery {
  return readTenantQuery(params);
}
