import { type AdminOrder, MAX_CURSOR_LENGTH, UUID_PATTERN } from "./types";

/**
 * Safe view of one admin order. Only the fields this console renders are
 * copied out of the gateway body, including only the known nested fields, so
 * additive response properties such as a license envelope or provider
 * identifiers never reach page props.
 *
 * Enum strings are deliberately widened to `string`: commerce v1 is additive,
 * so an unknown status value must render neutrally instead of causing the
 * whole page to be discarded. Mutation controls narrow opt-in separately.
 */
export type AdminOrderView = {
  orderId: string;
  subscriptionId: string;
  offerId?: string;
  productFamilyId?: string;
  tier: AdminOrder["tier"];
  addOnCodes: string[];
  total: { amountMinor: number; currency: string };
  status: string;
  revision: number;
  createdAt: string;
  updatedAt: string;
  payment: { status: string; paidThrough: string | null };
  approval: {
    status: string;
    actorId: string | null;
    reason: string | null;
    occurredAt: string | null;
  };
  fulfillment: {
    status: string;
    placementId: string | null;
    evidenceReference: string | null;
    observedAt: string | null;
    failureCode: string | null;
  };
  audit: {
    orderId: string;
    actorId: string;
    action: string;
    reason: string | null;
    occurredAt: string;
  }[];
};

export type AdminOrderPageView = {
  items: AdminOrderView[];
  nextCursor: string | null;
};

export type OrganizationView = {
  tenantId: string;
  displayName: string;
};

export type OrderSummaryView = {
  orderId: string;
  subscriptionId: string | null;
  status: string;
  createdAt: string;
  fulfillmentStatus: string | null;
};

export type QueueRowView = {
  organization: OrganizationView;
  order: OrderSummaryView;
  queueStatus: string;
};

export type OrganizationPageView = {
  items: OrganizationView[];
  nextCursor: string | null;
};

export type QueuePageView = {
  items: QueueRowView[];
  nextCursor: string | null;
};

export type WorkspaceView = {
  organization: OrganizationView;
  recentOrders: OrderSummaryView[];
};

const CURRENCY_PATTERN = /^[A-Z]{3}$/u;
const STATUS_PATTERN = /^[A-Za-z][A-Za-z0-9_-]{0,63}$/u;
const ADD_ON_CODE_PATTERN = /^[A-Za-z][A-Za-z0-9_-]{0,63}$/u;
const PRODUCT_FAMILY_PATTERN = /^[a-z][a-z0-9-]{0,63}$/u;
const MAX_ADD_ON_CODE_LENGTH = 64;
const MAX_OFFER_ID_LENGTH = 64;
const MAX_DISPLAY_NAME_LENGTH = 120;
const MAX_OFFERS = 20;
const MAX_ADD_ONS_PER_OFFER = 20;
const MAX_AUDIT_ENTRIES = 200;
const MAX_PAGE_ITEMS = 100;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function isNonEmptyString(value: unknown, maxLength: number): value is string {
  return typeof value === "string" && value.length > 0 && value.length <= maxLength;
}

/**
 * Matches the Orders API's code-point limits for offer identifiers and display
 * names. Supplementary characters count once, unlike JavaScript's UTF-16 length.
 */
function isNonEmptyCodePointString(value: unknown, maxCodePoints: number): value is string {
  if (typeof value !== "string" || value.length === 0) return false;
  let count = 0;
  for (let index = 0; index < value.length; index += 1) {
    const codePoint = value.codePointAt(index);
    if (codePoint === undefined) return false;
    count += 1;
    if (count > maxCodePoints) return false;
    if (codePoint > 0xffff) index += 1;
  }
  return true;
}

function isTimestamp(value: unknown): value is string {
  return isNonEmptyString(value, 512);
}

function isRevision(value: unknown): value is number {
  return (
    typeof value === "number" && Number.isInteger(value) && value >= 1 && value <= 4_294_967_295
  );
}

/** A bounded identifier token; unknown additive enum values still render. */
function isStatusToken(value: unknown): value is string {
  return typeof value === "string" && STATUS_PATTERN.test(value);
}

function readNullableTimestamp(value: unknown): string | null | undefined {
  if (value === null) return null;
  return isTimestamp(value) ? value : undefined;
}

function readNullableString(value: unknown, maxLength: number): string | null | undefined {
  if (value === null) return null;
  return isNonEmptyString(value, maxLength) ? value : undefined;
}

function readMoney(value: unknown): AdminOrderView["total"] | null {
  if (!isRecord(value)) return null;
  const { amountMinor, currency } = value;
  if (
    typeof amountMinor !== "number" ||
    !Number.isInteger(amountMinor) ||
    amountMinor < 1 ||
    amountMinor > Number.MAX_SAFE_INTEGER
  ) {
    return null;
  }
  if (typeof currency !== "string" || !CURRENCY_PATTERN.test(currency)) return null;
  return { amountMinor, currency };
}

function readPayment(value: unknown): AdminOrderView["payment"] | null {
  if (!isRecord(value)) return null;
  const status = isStatusToken(value.status) ? value.status : null;
  const paidThrough = readNullableTimestamp(value.paidThrough);
  if (status === null || paidThrough === undefined) return null;
  return { status, paidThrough };
}

function readApproval(value: unknown): AdminOrderView["approval"] | null {
  if (!isRecord(value)) return null;
  const status = isStatusToken(value.status) ? value.status : null;
  const actorId = readNullableString(value.actorId, 128);
  const reason = readNullableString(value.reason, 512);
  const occurredAt = readNullableTimestamp(value.occurredAt);
  if (
    status === null ||
    actorId === undefined ||
    reason === undefined ||
    occurredAt === undefined
  ) {
    return null;
  }
  return { status, actorId, reason, occurredAt };
}

function readFulfillment(value: unknown): AdminOrderView["fulfillment"] | null {
  if (!isRecord(value)) return null;
  const status = isStatusToken(value.status) ? value.status : null;
  const placementId =
    value.placementId === null ? null : isUuid(value.placementId) ? value.placementId : undefined;
  const evidenceReference = readNullableString(value.evidenceReference, 512);
  const observedAt = readNullableTimestamp(value.observedAt);
  const failureCode =
    value.failureCode === null
      ? null
      : isStatusToken(value.failureCode)
        ? value.failureCode
        : undefined;
  if (
    status === null ||
    placementId === undefined ||
    evidenceReference === undefined ||
    observedAt === undefined ||
    failureCode === undefined
  ) {
    return null;
  }
  return { status, placementId, evidenceReference, observedAt, failureCode };
}

function readAuditEntry(value: unknown): AdminOrderView["audit"][number] | null {
  if (!isRecord(value)) return null;
  const orderId = value.orderId;
  const actorId = isNonEmptyString(value.actorId, 128) ? value.actorId : null;
  const action = isStatusToken(value.action) ? value.action : null;
  const reason = readNullableString(value.reason, 512);
  const occurredAt = isTimestamp(value.occurredAt) ? value.occurredAt : null;
  if (
    !isUuid(orderId) ||
    actorId === null ||
    action === null ||
    reason === undefined ||
    occurredAt === null
  ) {
    return null;
  }
  return { orderId, actorId, action, reason, occurredAt };
}

function readAudit(value: unknown): AdminOrderView["audit"] | null {
  if (!Array.isArray(value) || value.length > MAX_AUDIT_ENTRIES) return null;
  const entries: AdminOrderView["audit"] = [];
  for (const entry of value) {
    const parsed = readAuditEntry(entry);
    if (parsed === null) return null;
    entries.push(parsed);
  }
  return entries;
}

function readAddOnCodes(value: unknown): string[] | null {
  if (!Array.isArray(value)) return null;
  const codes: string[] = [];
  for (const code of value) {
    if (!isNonEmptyString(code, MAX_ADD_ON_CODE_LENGTH)) return null;
    codes.push(code);
  }
  return codes;
}

/** Validates and projects one gateway order, or returns null for a foreign shape. */
export function readAdminOrderView(value: unknown): AdminOrderView | null {
  if (!isRecord(value)) return null;
  const tier = value.tier;
  if (tier !== "shared" && tier !== "dedicated") return null;

  const orderId = value.orderId;
  const subscriptionId = value.subscriptionId;
  const status = value.status;
  const revision = value.revision;
  const createdAt = value.createdAt;
  const updatedAt = value.updatedAt;
  if (
    !isUuid(orderId) ||
    !isUuid(subscriptionId) ||
    !isStatusToken(status) ||
    !isRevision(revision) ||
    !isTimestamp(createdAt) ||
    !isTimestamp(updatedAt)
  ) {
    return null;
  }

  const addOnCodes = readAddOnCodes(value.addOnCodes);
  const total = readMoney(value.total);
  const payment = readPayment(value.payment);
  const approval = readApproval(value.approval);
  const fulfillment = readFulfillment(value.fulfillment);
  const audit = readAudit(value.audit);
  const offerId = isNonEmptyCodePointString(value.offerId, MAX_OFFER_ID_LENGTH)
    ? value.offerId
    : undefined;
  const productFamilyId =
    typeof value.productFamilyId === "string" && PRODUCT_FAMILY_PATTERN.test(value.productFamilyId)
      ? value.productFamilyId
      : undefined;
  if (
    addOnCodes === null ||
    total === null ||
    payment === null ||
    approval === null ||
    fulfillment === null ||
    audit === null
  ) {
    return null;
  }

  return {
    orderId,
    subscriptionId,
    ...(offerId === undefined ? {} : { offerId }),
    ...(productFamilyId === undefined ? {} : { productFamilyId }),
    tier,
    addOnCodes,
    total,
    status,
    revision,
    createdAt,
    updatedAt,
    payment,
    approval,
    fulfillment,
    audit,
  };
}

function readOrganization(value: unknown): OrganizationView | null {
  if (!isRecord(value)) return null;
  if (!isUuid(value.tenantId) || !isNonEmptyString(value.displayName, 512)) return null;
  return { tenantId: value.tenantId, displayName: value.displayName };
}

function readOrderSummary(value: unknown): OrderSummaryView | null {
  if (!isRecord(value)) return null;
  const subscriptionId =
    value.subscriptionId === null
      ? null
      : isUuid(value.subscriptionId)
        ? value.subscriptionId
        : undefined;
  const status = isStatusToken(value.status) ? value.status : null;
  const createdAt = isTimestamp(value.createdAt) ? value.createdAt : null;
  const fulfillmentStatus =
    value.fulfillmentStatus === null
      ? null
      : isStatusToken(value.fulfillmentStatus)
        ? value.fulfillmentStatus
        : undefined;
  if (
    !isUuid(value.orderId) ||
    subscriptionId === undefined ||
    status === null ||
    createdAt === null ||
    fulfillmentStatus === undefined
  ) {
    return null;
  }
  return {
    orderId: value.orderId,
    subscriptionId,
    status,
    createdAt,
    fulfillmentStatus,
  };
}

function readNextCursor(value: unknown): string | null | undefined {
  if (value === null) return null;
  return isCursor(value) ? value : undefined;
}

export function readOrganizationPageView(value: unknown): OrganizationPageView | null {
  if (!isRecord(value) || !Array.isArray(value.items) || value.items.length > MAX_PAGE_ITEMS) {
    return null;
  }
  const items: OrganizationView[] = [];
  for (const item of value.items) {
    const parsed = readOrganization(item);
    if (parsed === null) return null;
    items.push(parsed);
  }
  const nextCursor = readNextCursor(value.nextCursor);
  return nextCursor === undefined ? null : { items, nextCursor };
}

export function readOrganizationView(value: unknown): OrganizationView | null {
  return readOrganization(value);
}

export function readWorkspaceView(value: unknown): WorkspaceView | null {
  if (!isRecord(value)) return null;
  const organization = readOrganization(value.organization);
  if (
    organization === null ||
    !Array.isArray(value.recentOrders) ||
    value.recentOrders.length > 10
  ) {
    return null;
  }
  const recentOrders: OrderSummaryView[] = [];
  for (const item of value.recentOrders) {
    const parsed = readOrderSummary(item);
    if (parsed === null) return null;
    recentOrders.push(parsed);
  }
  return { organization, recentOrders };
}

export function readQueuePageView(value: unknown): QueuePageView | null {
  if (!isRecord(value) || !Array.isArray(value.items) || value.items.length > MAX_PAGE_ITEMS) {
    return null;
  }
  const items: QueueRowView[] = [];
  for (const item of value.items) {
    if (!isRecord(item)) return null;
    const organization = readOrganization(item.organization);
    const order = readOrderSummary(item.order);
    const queueStatus = isStatusToken(item.queueStatus) ? item.queueStatus : null;
    if (organization === null || order === null || queueStatus === null) return null;
    items.push({ organization, order, queueStatus });
  }
  const nextCursor = readNextCursor(value.nextCursor);
  return nextCursor === undefined ? null : { items, nextCursor };
}

export type AdminAddOnView = {
  code: string;
  productFamilyId: string;
  displayName: string;
  price: AdminOrderView["total"];
};

export type AdminOfferView = {
  offerId: string;
  productFamilyId: string;
  tier: AdminOrder["tier"];
  displayName: string;
  basePrice: AdminOrderView["total"];
  addOns: AdminAddOnView[];
};

export type AdminCatalogView = {
  offers: AdminOfferView[];
};

function readAdminAddOnView(value: unknown): AdminAddOnView | null {
  if (!isRecord(value)) return null;
  const { code, productFamilyId } = value;
  const displayName = isNonEmptyCodePointString(value.displayName, MAX_DISPLAY_NAME_LENGTH)
    ? value.displayName
    : null;
  const price = readMoney(value.price);
  if (
    typeof code !== "string" ||
    !ADD_ON_CODE_PATTERN.test(code) ||
    typeof productFamilyId !== "string" ||
    !PRODUCT_FAMILY_PATTERN.test(productFamilyId) ||
    displayName === null ||
    price === null
  ) {
    return null;
  }
  return { code, productFamilyId, displayName, price };
}

function readAdminOfferView(value: unknown): AdminOfferView | null {
  if (!isRecord(value)) return null;
  const tier = value.tier;
  if (tier !== "shared" && tier !== "dedicated") return null;
  const { offerId, productFamilyId } = value;
  const displayName = isNonEmptyCodePointString(value.displayName, MAX_DISPLAY_NAME_LENGTH)
    ? value.displayName
    : null;
  const basePrice = readMoney(value.basePrice);
  if (
    !isNonEmptyCodePointString(offerId, MAX_OFFER_ID_LENGTH) ||
    typeof productFamilyId !== "string" ||
    !PRODUCT_FAMILY_PATTERN.test(productFamilyId) ||
    displayName === null ||
    basePrice === null ||
    !Array.isArray(value.addOns) ||
    value.addOns.length > MAX_ADD_ONS_PER_OFFER
  ) {
    return null;
  }
  const addOns: AdminAddOnView[] = [];
  for (const addOn of value.addOns) {
    const parsed = readAdminAddOnView(addOn);
    if (parsed === null) return null;
    addOns.push(parsed);
  }
  return { offerId, productFamilyId, tier, displayName, basePrice, addOns };
}

/** Validates and projects the staff catalog, or returns null for a foreign shape. */
export function readAdminCatalogView(value: unknown): AdminCatalogView | null {
  if (!isRecord(value)) return null;
  if (
    !Array.isArray(value.offers) ||
    value.offers.length === 0 ||
    value.offers.length > MAX_OFFERS
  ) {
    return null;
  }
  const offers: AdminOfferView[] = [];
  for (const offer of value.offers) {
    const parsed = readAdminOfferView(offer);
    if (parsed === null) return null;
    offers.push(parsed);
  }
  return { offers };
}

export function readAdminOrderPageView(value: unknown): AdminOrderPageView | null {
  if (!isRecord(value)) return null;
  if (!Array.isArray(value.items) || value.items.length > MAX_PAGE_ITEMS) return null;
  const items: AdminOrderView[] = [];
  for (const item of value.items) {
    const parsed = readAdminOrderView(item);
    if (parsed === null) return null;
    items.push(parsed);
  }
  const nextCursor = value.nextCursor;
  if (nextCursor === null) return { items, nextCursor };
  if (!isCursor(nextCursor)) return null;
  return { items, nextCursor };
}

export function isUuid(value: unknown): value is string {
  return typeof value === "string" && UUID_PATTERN.test(value);
}

export function isCursor(value: unknown): value is string {
  return isNonEmptyString(value, MAX_CURSOR_LENGTH);
}

export function problemCode(value: unknown): string | null {
  return isRecord(value) && typeof value.code === "string" ? value.code : null;
}
