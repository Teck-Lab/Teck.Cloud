import { describe, expect, it } from "bun:test";
import {
  callAt,
  jsonResponse,
  makeDeps,
  makeGateway,
  ORDER_ID,
  TENANT_ID,
} from "./fixtures.testing";
import { createAdminCommerce } from "./orders";

const headers = new Headers({ cookie: "teck-admin.session=secret" });
const organization = { tenantId: TENANT_ID, displayName: "Commerce tenant one" };
const otherOrganization = {
  tenantId: "8a7b6c5d-4e3f-4210-9a8b-7c6d5e4f3021",
  displayName: "Commerce tenant two",
};
const summary = {
  orderId: ORDER_ID,
  subscriptionId: null,
  status: "pendingReadiness",
  createdAt: "2026-11-23T19:15:00Z",
  fulfillmentStatus: "verifying",
};
const queueRow = {
  organization,
  order: summary,
  queueStatus: "paid_not_ready",
};

describe("admin organization discovery", () => {
  it("searches by trimmed name, forwards the cursor and projects only organization fields", async () => {
    const body = {
      items: [{ ...organization, privateNote: "organization-secret" }, otherOrganization],
      nextCursor: "opaque+/=",
      internalTrace: "trace-secret",
    };
    const { calls, fetch } = makeGateway([
      jsonResponse(200, body),
      jsonResponse(200, { items: [otherOrganization], nextCursor: null }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const first = await commerce.searchOrganizations(headers, {
      name: "  CoMmErCe  ",
      cursor: null,
    });
    expect(first.kind).toBe("ok");
    if (first.kind !== "ok") throw new Error("expected search page");
    expect(first.items).toEqual([organization, otherOrganization]);
    expect(first.nextCursor).toBe("opaque+/=");
    expect(first.cursor).toBeNull();
    expect(first.baseHref).toBe("/orders?name=CoMmErCe");
    const firstUrl = new URL(callAt(calls, 0).url);
    expect(firstUrl.pathname).toBe("/v1/admin/commerce/organizations");
    expect(firstUrl.searchParams.get("name")).toBe("CoMmErCe");
    expect(firstUrl.searchParams.get("limit")).toBe("25");
    expect(firstUrl.searchParams.get("cursor")).toBeNull();

    const second = await commerce.searchOrganizations(headers, {
      name: "CoMmErCe",
      cursor: first.nextCursor,
    });
    if (second.kind !== "ok") throw new Error("expected continuation page");
    const secondUrl = new URL(callAt(calls, 1).url);
    expect(secondUrl.searchParams.get("cursor")).toBe("opaque+/=");
    expect(second.nextCursor).toBeNull();
    expect(second.cursor).toBe("opaque+/=");
    expect(JSON.stringify(first)).not.toContain("organization-secret");
    expect(JSON.stringify(first)).not.toContain("trace-secret");
  });

  it("rejects invalid names and oversized cursors without fetching", async () => {
    const { calls, fetch } = makeGateway([]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const shortName = await commerce.searchOrganizations(headers, { name: " a ", cursor: null });
    const tooLong = await commerce.searchOrganizations(headers, {
      name: "x".repeat(101),
      cursor: null,
    });
    const badCursor = await commerce.searchOrganizations(headers, {
      name: "Commerce",
      cursor: "x".repeat(513),
    });

    expect(shortName.kind).toBe("invalid");
    expect(tooLong.kind).toBe("invalid");
    expect(badCursor.kind).toBe("cursorRejected");
    if (badCursor.kind === "cursorRejected") {
      expect(badCursor.firstPageHref).toBe("/orders?name=Commerce");
    }
    expect(calls).toHaveLength(0);
  });

  it("maps search failures and rejects malformed organization pages", async () => {
    const { fetch } = makeGateway([
      jsonResponse(400, { status: 400, code: "invalid_request" }),
      jsonResponse(401, { status: 401, code: "unauthenticated" }),
      jsonResponse(403, { status: 403, code: "forbidden" }),
      jsonResponse(503, { status: 503, code: "dependency_unavailable" }),
      jsonResponse(200, { items: [{ tenantId: TENANT_ID }], nextCursor: null }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    expect(
      (await commerce.searchOrganizations(headers, { name: "Commerce", cursor: null })).kind,
    ).toBe("invalid");
    expect(
      (await commerce.searchOrganizations(headers, { name: "Commerce", cursor: null })).kind,
    ).toBe("unauthorized");
    expect(
      (await commerce.searchOrganizations(headers, { name: "Commerce", cursor: null })).kind,
    ).toBe("forbidden");
    expect(
      (await commerce.searchOrganizations(headers, { name: "Commerce", cursor: null })).kind,
    ).toBe("unavailable");
    expect(
      (await commerce.searchOrganizations(headers, { name: "Commerce", cursor: null })).kind,
    ).toBe("error");
  });
});

describe("admin exact order lookup and workspace", () => {
  it("resolves an exact order UUID to its organization without a tenant hint", async () => {
    const { calls, fetch } = makeGateway([
      jsonResponse(200, { ...organization, internalTrace: "trace-secret" }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.lookupOrder(headers, { orderId: ORDER_ID });

    expect(result).toEqual({ kind: "ok", organization });
    expect(callAt(calls, 0).url).toBe(
      `https://gateway.example/v1/admin/commerce/order-lookup/${ORDER_ID}`,
    );
    expect(JSON.stringify(result)).not.toContain("trace-secret");
  });

  it("rejects malformed lookup UUIDs before fetching and maps no-match identically", async () => {
    const { calls, fetch } = makeGateway([jsonResponse(404, { status: 404, code: "not_found" })]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const invalid = await commerce.lookupOrder(headers, { orderId: "not-a-uuid" });
    expect(invalid.kind).toBe("invalid");
    expect((await commerce.lookupOrder(headers, { orderId: ORDER_ID })).kind).toBe("notFound");
    expect(calls).toHaveLength(1);
  });

  it("opens a workspace with nullable recent order fields and maps forbidden", async () => {
    const { calls, fetch } = makeGateway([
      jsonResponse(200, {
        organization,
        recentOrders: [summary, { ...summary, orderId: "6a23f76c-1b07-47bb-9bd2-a23fdf051d20" }],
        audit: "must-not-surface",
      }),
      jsonResponse(403, { status: 403, code: "forbidden" }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.getWorkspace(headers, { tenantId: TENANT_ID });
    expect(result.kind).toBe("ok");
    if (result.kind !== "ok") throw new Error("expected workspace");
    expect(result.organization).toEqual(organization);
    expect(result.recentOrders[0]?.subscriptionId).toBeNull();
    expect(result.recentOrders[0]?.fulfillmentStatus).toBe("verifying");
    expect(JSON.stringify(result)).not.toContain("must-not-surface");
    expect(callAt(calls, 0).url).toBe(
      `https://gateway.example/v1/admin/commerce/tenants/${TENANT_ID}/workspace`,
    );

    expect((await commerce.getWorkspace(headers, { tenantId: TENANT_ID })).kind).toBe("forbidden");
    expect((await commerce.getWorkspace(headers, { tenantId: "not-a-uuid" })).kind).toBe("invalid");
    expect(calls).toHaveLength(2);
  });
});

describe("admin order work queue", () => {
  it("forwards status, inclusive age bounds, limit and cursor and projects bounded rows", async () => {
    const { calls, fetch } = makeGateway([
      jsonResponse(200, {
        items: [
          {
            ...queueRow,
            audit: "queue-secret",
            organization: { ...organization, privateNote: "org-secret" },
            order: { ...summary, evidenceReference: "evidence-secret" },
          },
        ],
        nextCursor: "next-cursor",
      }),
    ]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.listWorkQueue(headers, {
      filter: { status: "paid_not_ready", minAgeHours: 24, maxAgeHours: 48 },
      cursor: null,
    });

    expect(result.kind).toBe("ok");
    if (result.kind !== "ok") throw new Error("expected queue page");
    expect(result.items).toEqual([queueRow]);
    expect(result.nextCursor).toBe("next-cursor");
    expect(result.baseHref).toBe(
      "/orders/queue?status=paid_not_ready&minAgeHours=24&maxAgeHours=48",
    );
    const url = new URL(callAt(calls, 0).url);
    expect(url.pathname).toBe("/v1/admin/commerce/order-work-queue");
    expect(url.searchParams.get("status")).toBe("paid_not_ready");
    expect(url.searchParams.get("minAgeHours")).toBe("24");
    expect(url.searchParams.get("maxAgeHours")).toBe("48");
    expect(url.searchParams.get("limit")).toBe("25");
    expect(url.searchParams.get("cursor")).toBeNull();
    expect(JSON.stringify(result)).not.toContain("queue-secret");
    expect(JSON.stringify(result)).not.toContain("org-secret");
    expect(JSON.stringify(result)).not.toContain("evidence-secret");
  });

  it("rejects inverted or out-of-range queue filters and oversized cursors before fetching", async () => {
    const { calls, fetch } = makeGateway([]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const inverted = await commerce.listWorkQueue(headers, {
      filter: { status: null, minAgeHours: 25, maxAgeHours: 24 },
      cursor: null,
    });
    const outOfRange = await commerce.listWorkQueue(headers, {
      filter: { status: null, minAgeHours: null, maxAgeHours: 8761 },
      cursor: null,
    });
    const badStatus = await commerce.listWorkQueue(headers, {
      filter: { status: "active", minAgeHours: null, maxAgeHours: null },
      cursor: null,
    });
    const badCursor = await commerce.listWorkQueue(headers, {
      filter: { status: null, minAgeHours: null, maxAgeHours: null },
      cursor: "x".repeat(513),
    });

    expect(inverted.kind).toBe("invalid");
    expect(outOfRange.kind).toBe("invalid");
    expect(badStatus.kind).toBe("invalid");
    expect(badCursor.kind).toBe("cursorRejected");
    expect(calls).toHaveLength(0);
  });

  it("maps rejected queue continuations to the first filtered page", async () => {
    const { fetch } = makeGateway([jsonResponse(400, { status: 400, code: "invalid_request" })]);
    const commerce = createAdminCommerce(makeDeps(fetch));

    const result = await commerce.listWorkQueue(headers, {
      filter: { status: "awaiting_approval", minAgeHours: 24, maxAgeHours: null },
      cursor: "expired-cursor",
    });

    expect(result.kind).toBe("cursorRejected");
    if (result.kind !== "cursorRejected") throw new Error("expected rejection");
    expect(result.firstPageHref).toBe("/orders/queue?status=awaiting_approval&minAgeHours=24");
  });
});
