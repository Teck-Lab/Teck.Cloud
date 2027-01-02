import { describe, expect, it } from "bun:test";
import {
  ACTOR_ID,
  callAt,
  EVIDENCE_REFERENCE,
  jsonResponse,
  makeAdminOrder,
  makeCatalogOffer,
  makeDeps,
  makeGateway,
  makeOrderPage,
  ORDER_ID,
  OTHER_TENANT_ID,
  PLACEMENT_ID,
  requestHeader,
  TENANT_ID,
} from "./fixtures.testing";
import { createAdminCommerce } from "./orders";
import type { AdminOrderView } from "./validate";

const headers = new Headers({ cookie: "teck-admin.session=secret" });
const FOREIGN_ORDER_ID = "9d8c7b6a-5f4e-4d3c-8b2a-190807060504";

function supplementaryText(codePoints: number): string {
  return `${"a".repeat(codePoints - 1)}\u{1f600}`;
}

describe("admin order reads", () => {
  it("reads fixed-size pages, passes the opaque cursor through encoding, then exhausts", async () => {
    const first = makeOrderPage([makeAdminOrder()], "opaque+/=cursor");
    const second = makeOrderPage([makeAdminOrder()], null);
    const { calls, fetch } = makeGateway([jsonResponse(200, first), jsonResponse(200, second)]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const pageOne = await commerce.listOrders(headers, {
      tenantId: TENANT_ID,
      cursor: null,
    });
    if (pageOne.kind !== "ok") throw new Error("expected first page");
    expect(pageOne.items).toHaveLength(1);
    expect(pageOne.nextCursor).toBe("opaque+/=cursor");
    expect(new URL(callAt(calls, 0).url).searchParams.get("limit")).toBe("25");
    expect(new URL(callAt(calls, 0).url).searchParams.get("cursor")).toBeNull();

    const pageTwo = await commerce.listOrders(headers, {
      tenantId: TENANT_ID,
      cursor: pageOne.nextCursor,
    });
    if (pageTwo.kind !== "ok") throw new Error("expected second page");
    expect(new URL(callAt(calls, 1).url).searchParams.get("limit")).toBe("25");
    expect(new URL(callAt(calls, 1).url).searchParams.get("cursor")).toBe("opaque+/=cursor");
    expect(pageTwo.nextCursor).toBeNull();
    expect(calls).toHaveLength(2);
  });

  it("starts a changed tenant at the first page without a stale cursor", async () => {
    const { calls, fetch } = makeGateway([
      jsonResponse(200, makeOrderPage([makeAdminOrder()], "tenant-a-cursor")),
      jsonResponse(200, makeOrderPage([makeAdminOrder()], null)),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const tenantA = await commerce.listOrders(headers, {
      tenantId: TENANT_ID,
      cursor: null,
    });
    if (tenantA.kind !== "ok") throw new Error("expected tenant A page");

    await commerce.listOrders(headers, {
      tenantId: OTHER_TENANT_ID,
      cursor: null,
    });

    const secondUrl = new URL(callAt(calls, 1).url);
    expect(secondUrl.pathname).toBe(`/v1/admin/commerce/tenants/${OTHER_TENANT_ID}/orders`);
    expect(secondUrl.searchParams.get("cursor")).toBeNull();
    expect(callAt(calls, 1).url).not.toContain("tenant-a-cursor");
  });

  it("does not fetch an invalid tenant or an oversized cursor", async () => {
    const { calls, fetch } = makeGateway([]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const badTenant = await commerce.listOrders(headers, {
      tenantId: "not-a-uuid",
      cursor: null,
    });
    const badCursor = await commerce.listOrders(headers, {
      tenantId: TENANT_ID,
      cursor: "x".repeat(513),
    });

    expect(badTenant.kind).toBe("invalidTenant");
    expect(badCursor.kind).toBe("cursorRejected");
    expect(calls).toHaveLength(0);
  });

  it("returns a first-page escape when the gateway rejects a cursor", async () => {
    const { calls, fetch } = makeGateway([
      jsonResponse(400, { status: 400, code: "invalid_request" }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.listOrders(headers, {
      tenantId: TENANT_ID,
      cursor: "expired-cursor",
    });

    expect(result.kind).toBe("cursorRejected");
    if (result.kind !== "cursorRejected") throw new Error("expected rejection");
    expect(result.firstPageHref).toBe(`/orders?tenantId=${TENANT_ID}`);
    expect(calls).toHaveLength(1);
  });

  it("returns an empty first page without inventing rows", async () => {
    const { fetch } = makeGateway([jsonResponse(200, makeOrderPage([], null))]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.listOrders(headers, {
      tenantId: TENANT_ID,
      cursor: null,
    });

    expect(result.kind).toBe("ok");
    if (result.kind !== "ok") throw new Error("expected empty page");
    expect(result.items).toEqual([]);
    expect(result.nextCursor).toBeNull();
  });

  it("does not fetch a detail request for non-UUID route values", async () => {
    const { calls, fetch } = makeGateway([]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.getOrder(headers, {
      tenantId: TENANT_ID,
      orderId: "../../etc/passwd",
    });

    expect(result.kind).toBe("invalid");
    expect(calls).toHaveLength(0);
  });

  it("rejects a successful detail body that names a different order", async () => {
    const foreign = makeAdminOrder({ orderId: FOREIGN_ORDER_ID });
    const { calls, fetch } = makeGateway([jsonResponse(200, foreign)]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.getOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
    });

    expect(result.kind).toBe("error");
    expect(JSON.stringify(result)).not.toContain(FOREIGN_ORDER_ID);
    expect(calls).toHaveLength(1);
  });

  it("projects only known order fields and known nested fields", async () => {
    const base = makeAdminOrder();
    const leaky: Record<string, unknown> = {
      ...base,
      license: { document: "foreign-license-document", keyId: "K1", revision: 1 },
      provider: "provider-reference",
      customerEmail: "customer@example.test",
      payment: { ...base.payment, cardLast4: "card-last4-secret" },
      approval: { ...base.approval, staffEmail: "staff@example.test" },
      fulfillment: { ...base.fulfillment, providerTrace: "trace-reference" },
      audit: [
        {
          orderId: ORDER_ID,
          actorId: ACTOR_ID,
          action: "approve",
          reason: "Verified purchase order.",
          occurredAt: "2026-11-23T20:05:00Z",
          privateNote: "private-audit-note",
        },
      ],
    };
    const { fetch } = makeGateway([
      jsonResponse(200, leaky),
      jsonResponse(200, { items: [leaky], nextCursor: null, internalTrace: "page-trace" }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.getOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
    });

    expect(result.kind).toBe("ok");
    if (result.kind !== "ok") throw new Error("expected detail");
    expect(result.order.orderId).toBe(ORDER_ID);
    expect(result.order.offerId).toBe("postgres-dedicated-monthly");
    expect(result.order.productFamilyId).toBe("postgresql");
    expect(result.order.audit).toHaveLength(1);
    expect(result.order.audit[0]?.action).toBe("approve");

    const page = await commerce.listOrders(headers, {
      tenantId: TENANT_ID,
      cursor: null,
    });
    expect(page.kind).toBe("ok");

    const serialized = JSON.stringify([result, page]);
    for (const secret of [
      "foreign-license-document",
      "provider-reference",
      "customer@example.test",
      "card-last4-secret",
      "staff@example.test",
      "trace-reference",
      "private-audit-note",
      "page-trace",
    ]) {
      expect(serialized).not.toContain(secret);
    }
  });

  it("keeps an unknown additive order status for neutral display", async () => {
    const additive: AdminOrderView = { ...makeAdminOrder(), status: "pendingReview" };
    const { fetch } = makeGateway([
      jsonResponse(200, additive),
      jsonResponse(200, { items: [additive], nextCursor: null }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const detail = await commerce.getOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
    });
    expect(detail.kind).toBe("ok");
    if (detail.kind !== "ok") throw new Error("expected detail");
    expect(detail.order.status).toBe("pendingReview");

    const page = await commerce.listOrders(headers, {
      tenantId: TENANT_ID,
      cursor: null,
    });
    expect(page.kind).toBe("ok");
    if (page.kind !== "ok") throw new Error("expected page");
    expect(page.items).toHaveLength(1);
    expect(JSON.stringify(page)).toContain('"status":"pendingReview"');
  });

  it("keeps saved offer and family identity and omits unknown history", async () => {
    const future = makeAdminOrder({
      offerId: "opaque/offer-v2",
      productFamilyId: "future-db",
    });
    const legacy = makeAdminOrder();
    delete legacy.offerId;
    delete legacy.productFamilyId;
    const { fetch } = makeGateway([
      jsonResponse(200, future),
      jsonResponse(200, legacy),
      jsonResponse(200, { items: [legacy], nextCursor: null }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const detail = await commerce.getOrder(headers, { tenantId: TENANT_ID, orderId: ORDER_ID });
    expect(detail.kind).toBe("ok");
    if (detail.kind !== "ok") throw new Error("expected detail");
    expect(detail.order.offerId).toBe("opaque/offer-v2");
    expect(detail.order.productFamilyId).toBe("future-db");

    const legacyDetail = await commerce.getOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
    });
    expect(legacyDetail.kind).toBe("ok");
    if (legacyDetail.kind !== "ok") throw new Error("expected legacy detail");
    expect("offerId" in legacyDetail.order).toBe(false);
    expect("productFamilyId" in legacyDetail.order).toBe(false);

    const page = await commerce.listOrders(headers, { tenantId: TENANT_ID, cursor: null });
    expect(page.kind).toBe("ok");
    if (page.kind !== "ok") throw new Error("expected page");
    const row = page.items[0];
    expect(row).toBeDefined();
    expect("offerId" in (row ?? {})).toBe(false);
    expect("productFamilyId" in (row ?? {})).toBe(false);
  });

  it("counts code points for the saved original offer ID at and over the limit", async () => {
    const atLimit = supplementaryText(64);
    const overLimit = supplementaryText(65);
    const { fetch } = makeGateway([
      jsonResponse(200, makeAdminOrder({ offerId: atLimit })),
      jsonResponse(200, makeAdminOrder({ offerId: overLimit })),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const accepted = await commerce.getOrder(headers, { tenantId: TENANT_ID, orderId: ORDER_ID });
    expect(accepted.kind).toBe("ok");
    if (accepted.kind !== "ok") throw new Error("expected detail");
    expect(accepted.order.offerId).toBe(atLimit);

    const rejected = await commerce.getOrder(headers, { tenantId: TENANT_ID, orderId: ORDER_ID });
    expect(rejected.kind).toBe("ok");
    if (rejected.kind !== "ok") throw new Error("expected detail");
    expect("offerId" in rejected.order).toBe(false);
  });

  it("drops malformed optional identity fields without rejecting the order", async () => {
    const malformed = makeAdminOrder({
      offerId: "",
      productFamilyId: "PostgreSQL",
    });
    const { fetch } = makeGateway([jsonResponse(200, malformed)]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.getOrder(headers, { tenantId: TENANT_ID, orderId: ORDER_ID });

    expect(result.kind).toBe("ok");
    if (result.kind !== "ok") throw new Error("expected detail");
    expect("offerId" in result.order).toBe(false);
    expect("productFamilyId" in result.order).toBe(false);
  });
});

describe("admin catalog reads", () => {
  it("reads the selected tenant's read-only catalog without a body", async () => {
    const offer = makeCatalogOffer({ addOns: [] });
    const { calls, fetch } = makeGateway([jsonResponse(200, { offers: [offer] })]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.getCatalog(headers, { tenantId: TENANT_ID });

    expect(result).toEqual({
      kind: "ok",
      tenantId: TENANT_ID,
      offers: [
        {
          offerId: "postgres-dedicated-monthly",
          productFamilyId: "postgresql",
          tier: "dedicated",
          displayName: "PostgreSQL dedicated monthly",
          basePrice: { amountMinor: 3000, currency: "USD" },
          addOns: [],
        },
      ],
    });
    expect(calls).toHaveLength(1);
    const call = callAt(calls, 0);
    expect(call.url).toBe(`https://gateway.example/v1/admin/commerce/tenants/${TENANT_ID}/catalog`);
    expect(call.init.method).toBe("GET");
    expect(call.init.body).toBeUndefined();
    expect(call.init.cache).toBe("no-store");
    expect(call.init.redirect).toBe("error");
    expect(call.init.credentials).toBe("omit");
    expect(requestHeader(call, "authorization")).toBe("Bearer fixture-token");
    expect(requestHeader(call, "cookie")).toBeNull();
    expect(requestHeader(call, "content-type")).toBeNull();
    expect(JSON.stringify(result)).not.toContain("fixture-token");
  });

  it("accepts the full 20-offer envelope in order", async () => {
    const offers = Array.from({ length: 20 }, (_, index) =>
      makeCatalogOffer({ offerId: `offer-${index}`, addOns: [] }),
    );
    const { fetch } = makeGateway([jsonResponse(200, { offers })]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.getCatalog(headers, { tenantId: TENANT_ID });

    expect(result.kind).toBe("ok");
    if (result.kind !== "ok") throw new Error("expected catalog");
    expect(result.offers.map((offer) => offer.offerId)).toEqual(
      offers.map((offer) => offer.offerId),
    );
  });

  it("accepts offer and add-on data at the code-point limits with supplementary characters", async () => {
    const base = makeCatalogOffer();
    const addOn = base.addOns[0];
    if (addOn === undefined) throw new Error("expected add-on fixture");
    const offerId = supplementaryText(64);
    const offerName = supplementaryText(120);
    const addOnName = supplementaryText(120);
    const offer = makeCatalogOffer({
      offerId,
      displayName: offerName,
      addOns: [{ ...addOn, displayName: addOnName }],
    });
    const { fetch } = makeGateway([jsonResponse(200, { offers: [offer] })]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.getCatalog(headers, { tenantId: TENANT_ID });

    expect(result.kind).toBe("ok");
    if (result.kind !== "ok") throw new Error("expected catalog");
    expect(result.offers[0]?.offerId).toBe(offerId);
    expect(result.offers[0]?.displayName).toBe(offerName);
    expect(result.offers[0]?.addOns[0]?.displayName).toBe(addOnName);
  });

  it("rejects catalog identifiers and names beyond the code-point limits", async () => {
    const base = makeCatalogOffer();
    const addOn = base.addOns[0];
    if (addOn === undefined) throw new Error("expected add-on fixture");
    const { fetch } = makeGateway([
      jsonResponse(200, {
        offers: [makeCatalogOffer({ offerId: supplementaryText(65) })],
      }),
      jsonResponse(200, {
        offers: [makeCatalogOffer({ displayName: supplementaryText(121) })],
      }),
      jsonResponse(200, {
        offers: [makeCatalogOffer({ addOns: [{ ...addOn, displayName: supplementaryText(121) }] })],
      }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    for (let attempt = 0; attempt < 3; attempt += 1) {
      const result = await commerce.getCatalog(headers, { tenantId: TENANT_ID });
      expect(result.kind).toBe("error");
    }
  });

  it("does not fetch a catalog for an invalid tenant or without a session", async () => {
    const { calls, fetch } = makeGateway([]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const badTenant = await commerce.getCatalog(headers, { tenantId: "not-a-uuid" });
    const noToken = await createAdminCommerce(
      makeDeps(fetch, { getAccessToken: async () => null }),
    ).getCatalog(headers, { tenantId: TENANT_ID });

    expect(badTenant.kind).toBe("invalidTenant");
    expect(noToken.kind).toBe("unauthorized");
    expect(calls).toHaveLength(0);
  });

  it("maps catalog denials and unavailability without retrying", async () => {
    const { calls, fetch } = makeGateway([
      jsonResponse(401, { status: 401, code: "unauthenticated" }),
      jsonResponse(403, { status: 403, code: "forbidden" }),
      jsonResponse(503, { status: 503, code: "dependency_unavailable" }),
      jsonResponse(400, { status: 400, code: "invalid_request" }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const unauthorized = await commerce.getCatalog(headers, { tenantId: TENANT_ID });
    const forbidden = await commerce.getCatalog(headers, { tenantId: TENANT_ID });
    const unavailable = await commerce.getCatalog(headers, { tenantId: TENANT_ID });
    const invalid = await commerce.getCatalog(headers, { tenantId: TENANT_ID });

    expect(unauthorized.kind).toBe("unauthorized");
    expect(forbidden.kind).toBe("forbidden");
    expect(unavailable.kind).toBe("unavailable");
    expect(invalid.kind).toBe("error");
    expect(calls.map((call) => call.init.method)).toEqual(["GET", "GET", "GET", "GET"]);
  });

  it("rejects an empty, oversized or malformed catalog response", async () => {
    const missingFamily: Record<string, unknown> = { ...makeCatalogOffer() };
    delete missingFamily.productFamilyId;
    const { fetch } = makeGateway([
      jsonResponse(200, { offers: [] }),
      jsonResponse(200, {
        offers: Array.from({ length: 21 }, (_, index) =>
          makeCatalogOffer({ offerId: `offer-${index}` }),
        ),
      }),
      jsonResponse(200, { offers: [missingFamily] }),
      jsonResponse(200, { offers: [makeCatalogOffer({ productFamilyId: "PostgreSQL" })] }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    for (let attempt = 0; attempt < 4; attempt += 1) {
      const result = await commerce.getCatalog(headers, { tenantId: TENANT_ID });
      expect(result.kind).toBe("error");
    }
  });

  it("projects only known catalog fields and keeps opaque future identifiers", async () => {
    const base = makeCatalogOffer();
    const addOn = base.addOns[0];
    if (addOn === undefined) throw new Error("expected add-on fixture");
    const offer = {
      ...base,
      offerId: "opaque/offer-v2",
      productFamilyId: "future-db",
      license: "foreign-license",
      provider: "provider-reference",
      internalTrace: "catalog-trace",
      addOns: [
        {
          ...addOn,
          productFamilyId: "future-db",
          privateNote: "private-addon-note",
        },
      ],
    };
    const { fetch } = makeGateway([
      jsonResponse(200, { offers: [offer], nextCursor: "page-secret" }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.getCatalog(headers, { tenantId: TENANT_ID });

    expect(result.kind).toBe("ok");
    if (result.kind !== "ok") throw new Error("expected catalog");
    expect(result.offers).toHaveLength(1);
    expect(result.offers[0]?.offerId).toBe("opaque/offer-v2");
    expect(result.offers[0]?.productFamilyId).toBe("future-db");
    expect(result.offers[0]?.addOns[0]?.productFamilyId).toBe("future-db");
    const serialized = JSON.stringify(result);
    for (const secret of [
      "foreign-license",
      "provider-reference",
      "catalog-trace",
      "private-addon-note",
      "page-secret",
    ]) {
      expect(serialized).not.toContain(secret);
    }
  });
});

describe("admin order mutations", () => {
  it("records a decision with a trimmed reason and expected revision", async () => {
    const updated = makeAdminOrder({ revision: 5 });
    const { calls, fetch } = makeGateway([jsonResponse(200, updated)]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "  Verified purchase order.  ",
      expectedRevision: 4,
    });

    expect(result.kind).toBe("updated");
    expect(calls).toHaveLength(1);
    const call = calls[0];
    expect(call?.init.method).toBe("POST");
    expect(call?.url).toBe(
      `https://gateway.example/v1/admin/commerce/tenants/${TENANT_ID}/orders/${ORDER_ID}/decision`,
    );
    expect(call?.init.body).toBe(
      JSON.stringify({
        decision: "approve",
        reason: "Verified purchase order.",
        expectedRevision: 4,
      }),
    );
    expect(new Headers(call?.init.headers).get("content-type")).toBe("application/json");
  });

  it("reads the current order once after a stale revision and never resubmits", async () => {
    const current = makeAdminOrder({ revision: 6, status: "pendingReadiness" });
    const { calls, fetch } = makeGateway([
      jsonResponse(409, { status: 409, code: "stale_revision" }),
      jsonResponse(200, current),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "reject",
      reason: "Purchase order mismatch.",
      expectedRevision: 4,
    });

    expect(result.kind).toBe("conflict");
    if (result.kind !== "conflict") throw new Error("expected conflict");
    expect(result.code).toBe("stale_revision");
    expect(result.order?.revision).toBe(6);
    expect(result.order?.approval.status).toBe("approved");
    expect(calls.map((call) => call.init.method)).toEqual(["POST", "GET"]);
    expect(calls).toHaveLength(2);
    expect(calls[1]?.url).toBe(
      `https://gateway.example/v1/admin/commerce/tenants/${TENANT_ID}/orders/${ORDER_ID}`,
    );
    expect(calls.filter((call) => call.init.method === "POST")).toHaveLength(1);
  });

  it("treats a final-state conflict as a conflict and still reads current state once", async () => {
    const current = makeAdminOrder({ status: "rejected", revision: 5 });
    const { calls, fetch } = makeGateway([
      jsonResponse(409, { status: 409, code: "invalid_transition" }),
      jsonResponse(200, current),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "Second attempt.",
      expectedRevision: 4,
    });

    expect(result.kind).toBe("conflict");
    expect(calls.map((call) => call.init.method)).toEqual(["POST", "GET"]);
  });

  it("does not refetch or retry on a transient failure", async () => {
    const { calls, fetch } = makeGateway([
      jsonResponse(503, { status: 503, code: "dependency_unavailable" }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "Verified.",
      expectedRevision: 4,
    });

    expect(result.kind).toBe("unavailable");
    expect(calls).toHaveLength(1);
  });

  it("does not send a reasonless decision or force an invalid transition", async () => {
    const { calls, fetch } = makeGateway([
      jsonResponse(409, { status: 409, code: "something_else" }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const reasonless = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "   ",
      expectedRevision: 4,
    });
    expect(reasonless.kind).toBe("invalid");
    expect(calls).toHaveLength(0);

    const unknownConflict = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "Verified.",
      expectedRevision: 4,
    });
    expect(unknownConflict.kind).toBe("error");
    expect(calls).toHaveLength(1);
  });

  it("maps mutation denial, expiry and missing orders without retrying", async () => {
    const { calls, fetch } = makeGateway([
      jsonResponse(403, { status: 403, code: "forbidden" }),
      jsonResponse(401, { status: 401, code: "unauthenticated" }),
      jsonResponse(404, { status: 404, code: "not_found" }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const forbidden = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "Verified.",
      expectedRevision: 4,
    });
    const expired = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "Verified.",
      expectedRevision: 4,
    });
    const missing = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "Verified.",
      expectedRevision: 4,
    });

    expect(forbidden.kind).toBe("forbidden");
    expect(expired.kind).toBe("unauthorized");
    expect(missing.kind).toBe("notFound");
    expect(calls.map((call) => call.init.method)).toEqual(["POST", "POST", "POST"]);
  });

  it("does not accept a mutation response that names a different order", async () => {
    const foreign = makeAdminOrder({ orderId: FOREIGN_ORDER_ID, revision: 5 });
    const { calls, fetch } = makeGateway([jsonResponse(200, foreign)]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "Verified.",
      expectedRevision: 4,
    });

    expect(result.kind).toBe("error");
    expect(JSON.stringify(result)).not.toContain(FOREIGN_ORDER_ID);
    expect(calls.map((call) => call.init.method)).toEqual(["POST"]);
  });

  it("never surfaces a foreign current order after a conflict", async () => {
    const foreign = makeAdminOrder({ orderId: FOREIGN_ORDER_ID, revision: 6 });
    const { calls, fetch } = makeGateway([
      jsonResponse(409, { status: 409, code: "stale_revision" }),
      jsonResponse(200, foreign),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "reject",
      reason: "Purchase order mismatch.",
      expectedRevision: 4,
    });

    expect(result.kind).toBe("conflict");
    if (result.kind !== "conflict") throw new Error("expected conflict");
    expect(result.order).toBeNull();
    expect(JSON.stringify(result)).not.toContain(FOREIGN_ORDER_ID);
    expect(calls.map((call) => call.init.method)).toEqual(["POST", "GET"]);
  });

  it("keeps an additive status from a mutation response without inventing actions", async () => {
    const additive: AdminOrderView = {
      ...makeAdminOrder({ revision: 5 }),
      status: "pendingReview",
    };
    const { fetch } = makeGateway([jsonResponse(200, additive)]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.decideOrder(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      decision: "approve",
      reason: "Verified.",
      expectedRevision: 4,
    });

    expect(result.kind).toBe("updated");
    if (result.kind !== "updated") throw new Error("expected update");
    expect(JSON.stringify(result)).toContain('"status":"pendingReview"');
  });

  it("records UUID placement evidence without any force-ready flag", async () => {
    const updated = makeAdminOrder({ revision: 5 });
    const { calls, fetch } = makeGateway([jsonResponse(200, updated)]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.recordPlacementEvidence(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      placementId: PLACEMENT_ID,
      evidenceReference: `  ${EVIDENCE_REFERENCE}  `,
      expectedRevision: 4,
    });

    expect(result.kind).toBe("updated");
    const call = calls[0];
    expect(call?.url).toBe(
      `https://gateway.example/v1/admin/commerce/tenants/${TENANT_ID}/orders/${ORDER_ID}/placement-evidence`,
    );
    expect(call?.init.body).toBe(
      JSON.stringify({
        placementId: PLACEMENT_ID,
        evidenceReference: EVIDENCE_REFERENCE,
        expectedRevision: 4,
      }),
    );
    expect(String(call?.init.body)).not.toContain("ready");
    expect(String(call?.init.body)).not.toContain("force");
  });

  it("rejects malformed placement evidence before any request", async () => {
    const { calls, fetch } = makeGateway([]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.recordPlacementEvidence(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      placementId: "not-a-uuid",
      evidenceReference: "evidence://ops/example",
      expectedRevision: 4,
    });

    expect(result.kind).toBe("invalid");
    expect(calls).toHaveLength(0);
  });

  it("reads the current order once after an evidence conflict", async () => {
    const current = makeAdminOrder({ revision: 8 });
    const { calls, fetch } = makeGateway([
      jsonResponse(409, { status: 409, code: "stale_revision" }),
      jsonResponse(200, current),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.recordPlacementEvidence(headers, {
      tenantId: TENANT_ID,
      orderId: ORDER_ID,
      placementId: PLACEMENT_ID,
      evidenceReference: EVIDENCE_REFERENCE,
      expectedRevision: 4,
    });

    expect(result.kind).toBe("conflict");
    expect(calls.map((call) => call.init.method)).toEqual(["POST", "GET"]);
  });
});
