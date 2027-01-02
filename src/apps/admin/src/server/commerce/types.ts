import type { components, paths } from "./api.generated";
import type { AdminOfferView, AdminOrderView } from "./validate";

/**
 * Server-only commerce types for the Admin console.
 *
 * DTOs are aliased from the generated, contract-derived client. Nothing in
 * this module may be imported by a browser component that sends or receives
 * gateway data; views receive already-projected values.
 */
export type AdminOrder = components["schemas"]["AdminOrder"];
export type AdminOrderPage = components["schemas"]["AdminOrderPage"];
export type AdminOffer = components["schemas"]["Offer"];
export type Organization = components["schemas"]["Organization"];
export type OrganizationPage = components["schemas"]["OrganizationPage"];
export type OrderSummary = components["schemas"]["OrderSummary"];
export type QueueStatus = components["schemas"]["QueueStatus"];
export type QueueRow = components["schemas"]["QueueRow"];
export type QueuePage = components["schemas"]["QueuePage"];
export type Workspace = components["schemas"]["Workspace"];

export type OrderRow = {
  id: string;
  href: string;
  tier: string;
  status: string;
  total: string;
  family: string;
};

export const ADMIN_ORDERS_PATH =
  "/v1/admin/commerce/tenants/{tenantId}/orders" satisfies keyof paths;
export const ADMIN_ORDER_PATH =
  "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}" satisfies keyof paths;
export const ADMIN_ORDER_DECISION_PATH =
  "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision" satisfies keyof paths;
export const ADMIN_PLACEMENT_EVIDENCE_PATH =
  "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence" satisfies keyof paths;
export const ADMIN_CATALOG_PATH =
  "/v1/admin/commerce/tenants/{tenantId}/catalog" satisfies keyof paths;
export const ADMIN_ORGANIZATIONS_PATH = "/v1/admin/commerce/organizations" satisfies keyof paths;
export const ADMIN_ORDER_LOOKUP_PATH =
  "/v1/admin/commerce/order-lookup/{orderId}" satisfies keyof paths;
export const ADMIN_WORKSPACE_PATH =
  "/v1/admin/commerce/tenants/{tenantId}/workspace" satisfies keyof paths;
export const ADMIN_WORK_QUEUE_PATH = "/v1/admin/commerce/order-work-queue" satisfies keyof paths;

/** The list endpoint always reads one fixed page size. */
export const ORDERS_PAGE_LIMIT = 25;
export const DISCOVERY_PAGE_LIMIT = 25;
export const MIN_AGE_HOURS = 0;
export const MAX_AGE_HOURS = 8760;
export const QUEUE_STATUSES = ["awaiting_approval", "paid_not_ready", "activation_failed"] as const;
export const MAX_CURSOR_LENGTH = 512;
export const MAX_REASON_LENGTH = 512;
export const MAX_EVIDENCE_REFERENCE_LENGTH = 512;
export const MAX_REVISION = 4_294_967_295;

/**
 * Keycloak organization UUIDs are canonical lowercase values. The gateway
 * applies the same shape, so a malformed route value must never be fetched.
 */
export const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/u;

export type FetchLike = (input: string, init: RequestInit) => Promise<Response>;

export type CommerceDeps = {
  gatewayUrl: string;
  fetch: FetchLike;
  getAccessToken: (headers: Headers) => Promise<string | null>;
  getScope: (headers: Headers) => Promise<string | null>;
};

export type StaffQueueFilter = {
  status: string | null;
  minAgeHours: number | null;
  maxAgeHours: number | null;
};

export type OrganizationSearchResult =
  | {
      kind: "ok";
      items: { tenantId: string; displayName: string }[];
      nextCursor: string | null;
      cursor: string | null;
      scope: string;
      query: string;
      baseHref: string;
    }
  | { kind: "invalid"; message: string }
  | { kind: "cursorRejected"; message: string; firstPageHref: string }
  | { kind: "unauthorized" }
  | { kind: "forbidden" }
  | { kind: "unavailable" }
  | { kind: "error"; message: string };

export type OrderLookupResult =
  | { kind: "ok"; organization: { tenantId: string; displayName: string } }
  | { kind: "invalid"; message: string }
  | { kind: "notFound" }
  | { kind: "unauthorized" }
  | { kind: "forbidden" }
  | { kind: "unavailable" }
  | { kind: "error"; message: string };

export type WorkspaceResult =
  | {
      kind: "ok";
      organization: { tenantId: string; displayName: string };
      recentOrders: {
        orderId: string;
        subscriptionId: string | null;
        status: string;
        createdAt: string;
        fulfillmentStatus: string | null;
      }[];
    }
  | { kind: "invalid"; message: string }
  | { kind: "unauthorized" }
  | { kind: "forbidden" }
  | { kind: "notFound" }
  | { kind: "unavailable" }
  | { kind: "error"; message: string };

export type WorkQueueResult =
  | {
      kind: "ok";
      items: {
        organization: { tenantId: string; displayName: string };
        order: {
          orderId: string;
          subscriptionId: string | null;
          status: string;
          createdAt: string;
          fulfillmentStatus: string | null;
        };
        queueStatus: string;
      }[];
      nextCursor: string | null;
      cursor: string | null;
      scope: string;
      baseHref: string;
      filter: StaffQueueFilter;
    }
  | { kind: "invalid"; message: string }
  | { kind: "cursorRejected"; message: string; firstPageHref: string }
  | { kind: "unauthorized" }
  | { kind: "forbidden" }
  | { kind: "unavailable" }
  | { kind: "error"; message: string };

export type OrdersLoadResult =
  | {
      kind: "ok";
      tenantId: string;
      cursor: string | null;
      items: AdminOrderView[];
      nextCursor: string | null;
      scope: string;
      baseHref: string;
    }
  | { kind: "selectTenant" }
  | { kind: "invalidTenant"; message: string }
  | { kind: "cursorRejected"; message: string; firstPageHref: string }
  | { kind: "unauthorized" }
  | { kind: "forbidden" }
  | { kind: "notFound"; message: string }
  | { kind: "unavailable" }
  | { kind: "error"; message: string };

export type OrderLoadResult =
  | { kind: "ok"; tenantId: string; orderId: string; order: AdminOrder }
  | { kind: "invalid"; message: string }
  | { kind: "unauthorized" }
  | { kind: "forbidden" }
  | { kind: "notFound" }
  | { kind: "unavailable" }
  | { kind: "error"; message: string };

export type CatalogLoadResult =
  | { kind: "ok"; tenantId: string; offers: AdminOfferView[] }
  | { kind: "selectTenant" }
  | { kind: "invalidTenant"; message: string }
  | { kind: "unauthorized" }
  | { kind: "forbidden" }
  | { kind: "unavailable" }
  | { kind: "error"; message: string };

export type MutationConflictCode = "stale_revision" | "invalid_transition";

export type MutationResult =
  | { kind: "updated"; order: AdminOrderView }
  | { kind: "conflict"; code: MutationConflictCode; order: AdminOrderView | null }
  | { kind: "invalid"; message: string }
  | { kind: "unauthorized" }
  | { kind: "forbidden" }
  | { kind: "notFound" }
  | { kind: "unavailable" }
  | { kind: "error"; message: string };

export type DecisionInput = {
  decision: "approve" | "reject";
  reason: string;
  expectedRevision: number;
};

export type PlacementEvidenceInput = {
  placementId: string;
  evidenceReference: string;
  expectedRevision: number;
};

export const MESSAGES = {
  selectTenant: "selectTenant",
  invalidTenant: "invalidTenant",
  rejectedCursor: "cursorExpired",
  unauthorized: "sessionExpired",
  forbidden: "unauthorized",
  unavailable: "unavailable",
  genericError: "loadFailed",
  notFound: "wrongOrganization",
  tenantNotFound: "tenantUnavailable",
  invalidOrder: "badOrderLink",
  invalidOrganizationName: "invalidOrganizationName",
  invalidOrderId: "invalidOrderId",
  invalidQueueFilter: "invalidQueueFilter",
  lookupNotFound: "lookupNotFound",
  workspaceUnavailable: "tenantUnavailable",
  queueEmpty: "workQueueEmpty",
} as const;

/**
 * ISO 4217 minor units do not always use hundredths: JPY has no fraction and
 * KWD has three decimals. Resolve the exponent through Intl, then split the
 * amount with BigInt so the minor-to-major ratio stays exact up to the
 * contract's safe-integer bound instead of accumulating binary float error.
 */
function formatMinorUnits(amountMinor: number, currency: string, locale: string): string {
  const formatter = new Intl.NumberFormat(locale, {
    style: "currency",
    currency,
  });
  const fractionDigits = formatter.resolvedOptions().maximumFractionDigits ?? 2;
  const scale = 10n ** BigInt(fractionDigits);
  const minor = BigInt(amountMinor);
  const fraction = (minor < 0n ? -minor : minor) % scale;

  return formatter
    .formatToParts(Number(minor / scale))
    .map((part) =>
      part.type === "fraction"
        ? { ...part, value: fraction.toString().padStart(fractionDigits, "0") }
        : part,
    )
    .map((part) => part.value)
    .join("");
}

export function formatMoney(total: AdminOrder["total"], locale = "en-US"): string {
  try {
    return formatMinorUnits(total.amountMinor, total.currency, locale);
  } catch {
    return `${(total.amountMinor / 100).toFixed(2)} ${total.currency}`;
  }
}

export function formatTimestamp(value: string | null, locale = "en"): string {
  if (value === null) return "Not recorded";
  const date = new Date(value);
  if (Number.isNaN(date.valueOf())) return value;
  return new Intl.DateTimeFormat(locale === "da" ? "da-DK" : "en-GB", {
    dateStyle: "medium",
    timeStyle: "short",
    timeZone: "UTC",
  }).format(date);
}

const KNOWN_PRODUCT_FAMILIES: Readonly<Record<string, string>> = {
  postgresql: "PostgreSQL",
};

/**
 * Product family identifiers are opaque and extensible. A known family uses
 * its product name, an unknown valid token stays visible as issued, and a
 * missing historical classification stays explicitly unavailable.
 */
export function formatProductFamily(
  productFamilyId: string | undefined,
  unavailable: string,
): string {
  if (productFamilyId === undefined) return unavailable;
  return Object.hasOwn(KNOWN_PRODUCT_FAMILIES, productFamilyId)
    ? (KNOWN_PRODUCT_FAMILIES[productFamilyId] as string)
    : productFamilyId;
}

export function toOrderRows(
  items: AdminOrderView[],
  tenantId: string,
  locale: string,
  familyUnavailable: string,
): OrderRow[] {
  return items.map((order) => ({
    id: order.orderId,
    href: `/orders/${tenantId}/${order.orderId}`,
    tier: order.tier,
    status: order.status,
    total: formatMoney(order.total, locale),
    family: formatProductFamily(order.productFamilyId, familyUnavailable),
  }));
}

export function workQueueFilterParams(filter: StaffQueueFilter): URLSearchParams {
  const search = new URLSearchParams();
  if (filter.status !== null) search.set("status", filter.status);
  if (filter.minAgeHours !== null) search.set("minAgeHours", String(filter.minAgeHours));
  if (filter.maxAgeHours !== null) search.set("maxAgeHours", String(filter.maxAgeHours));
  return search;
}

export function workQueueBaseHref(filter: StaffQueueFilter): string {
  const search = workQueueFilterParams(filter).toString();
  return search.length === 0 ? "/orders/queue" : `/orders/queue?${search}`;
}

export function organizationSearchHref(name: string, cursor: string | null): string {
  const base = `/orders?name=${encodeURIComponent(name)}`;
  return cursor === null ? base : `${base}&cursor=${encodeURIComponent(cursor)}`;
}

export function organizationLookupHref(orderId: string): string | null {
  return UUID_PATTERN.test(orderId) ? `/orders?orderId=${encodeURIComponent(orderId)}` : null;
}
