import {
  MAX_AGE_HOURS,
  MAX_CURSOR_LENGTH,
  MIN_AGE_HOURS,
  QUEUE_STATUSES,
  type StaffQueueFilter,
  UUID_PATTERN,
  workQueueBaseHref,
} from "./types";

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
export type OrganizationSearchQuery =
  | { kind: "none" }
  | { kind: "search"; name: string; cursor: string | null }
  | { kind: "cursorRejected"; name: string; firstPageHref: string }
  | { kind: "invalid"; attemptedName: string; message: string };

export type OrderLookupQuery =
  | { kind: "none" }
  | { kind: "lookup"; orderId: string }
  | { kind: "invalid"; attemptedOrderId: string; message: string };

export type WorkQueueQuery =
  | {
      kind: "ok";
      filter: StaffQueueFilter;
      cursor: string | null;
      baseHref: string;
    }
  | { kind: "cursorRejected"; filter: StaffQueueFilter; firstPageHref: string }
  | { kind: "invalid"; message: string };

const ORGANIZATION_NAME_PATTERN = /^\s*\S[\s\S]{0,98}\S\s*$/u;
const AGE_HOURS_PATTERN = /^(?:0|[1-9][0-9]*)$/u;

export function readOrganizationSearchQuery(params: OrderSearchParams): OrganizationSearchQuery {
  const raw = params.name;
  if (raw === undefined) return { kind: "none" };
  if (
    typeof raw !== "string" ||
    raw.length < 2 ||
    raw.length > 100 ||
    !ORGANIZATION_NAME_PATTERN.test(raw)
  ) {
    return {
      kind: "invalid",
      attemptedName: typeof raw === "string" ? raw : "",
      message: "invalidOrganizationName",
    };
  }
  const name = raw.trim();
  const cursor = params.cursor;
  if (cursor !== undefined && cursor !== "") {
    if (typeof cursor !== "string" || cursor.length > MAX_CURSOR_LENGTH) {
      return {
        kind: "cursorRejected",
        name,
        firstPageHref: `/orders?name=${encodeURIComponent(name)}`,
      };
    }
    return { kind: "search", name, cursor };
  }
  return { kind: "search", name, cursor: null };
}

export function readOrderLookupQuery(params: OrderSearchParams): OrderLookupQuery {
  const raw = params.orderId;
  if (raw === undefined) return { kind: "none" };
  if (typeof raw !== "string" || !UUID_PATTERN.test(raw)) {
    return {
      kind: "invalid",
      attemptedOrderId: typeof raw === "string" ? raw : "",
      message: "invalidOrderId",
    };
  }
  return { kind: "lookup", orderId: raw };
}

export function readWorkQueueQuery(params: OrderSearchParams): WorkQueueQuery {
  const statusRaw = singleValue(params.status);
  let status: string | null = null;
  if (statusRaw !== undefined && statusRaw !== "") {
    if (statusRaw === null || !(QUEUE_STATUSES as readonly string[]).includes(statusRaw)) {
      return { kind: "invalid", message: "invalidQueueFilter" };
    }
    status = statusRaw;
  }

  const parseAge = (raw: string | null | undefined): number | null | "invalid" => {
    if (raw === undefined || raw === "") return null;
    if (raw === null || !AGE_HOURS_PATTERN.test(raw)) return "invalid";
    const value = Number.parseInt(raw, 10);
    return Number.isSafeInteger(value) && value >= MIN_AGE_HOURS && value <= MAX_AGE_HOURS
      ? value
      : "invalid";
  };
  const minAgeHours = parseAge(singleValue(params.minAgeHours));
  const maxAgeHours = parseAge(singleValue(params.maxAgeHours));
  if (
    minAgeHours === "invalid" ||
    maxAgeHours === "invalid" ||
    (minAgeHours !== null && maxAgeHours !== null && minAgeHours > maxAgeHours)
  ) {
    return { kind: "invalid", message: "invalidQueueFilter" };
  }

  const filter: StaffQueueFilter = { status, minAgeHours, maxAgeHours };
  const baseHref = workQueueBaseHref(filter);
  const cursorRaw = singleValue(params.cursor);
  if (cursorRaw !== undefined && cursorRaw !== "") {
    if (cursorRaw === null || cursorRaw.length > MAX_CURSOR_LENGTH) {
      return { kind: "cursorRejected", filter, firstPageHref: baseHref };
    }
    return { kind: "ok", filter, cursor: cursorRaw, baseHref };
  }
  return { kind: "ok", filter, cursor: null, baseHref };
}

export function readWorkQueueFormValues(params: OrderSearchParams): {
  status: string;
  minAgeHours: string;
  maxAgeHours: string;
} {
  const status = singleValue(params.status);
  const minAgeHours = singleValue(params.minAgeHours);
  const maxAgeHours = singleValue(params.maxAgeHours);
  return {
    status: typeof status === "string" ? status : "",
    minAgeHours: typeof minAgeHours === "string" ? minAgeHours : "",
    maxAgeHours: typeof maxAgeHours === "string" ? maxAgeHours : "",
  };
}

export function readReturnHref(params: OrderSearchParams): string | null {
  const raw = singleValue(params.return);
  if (typeof raw !== "string" || !raw.startsWith("/orders") || raw.startsWith("//")) return null;
  if (raw.includes("\\")) return null;
  for (const character of raw) {
    const codePoint = character.codePointAt(0) ?? 0;
    if (codePoint <= 0x1f || codePoint === 0x7f) return null;
  }
  const next = raw[7];
  if (next !== undefined && next !== "/" && next !== "?" && next !== "#") return null;
  return raw;
}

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
