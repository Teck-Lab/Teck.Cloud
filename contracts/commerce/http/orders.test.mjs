import assert from "node:assert/strict";
import fs from "node:fs";
import test from "node:test";
import { parse } from "yaml";

const readJson = (file) =>
  JSON.parse(fs.readFileSync(new URL(`../examples/v1/${file}`, import.meta.url), "utf8"));
const customerDocument = parse(
  fs.readFileSync(new URL("v1/customer.openapi.yaml", import.meta.url), "utf8"),
);
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const ORDER_STATUSES = [
  "pendingPayment",
  "pendingApproval",
  "pendingReadiness",
  "active",
  "rejected",
  "failed",
];
const SAFE_INTEGER = 9007199254740991;
const MAX_UINT32 = 4294967295;
const PRODUCT_FAMILY_PATTERN = /^[a-z][a-z0-9-]{0,63}$/u;
const FIXTURE_OFFER_BY_TIER = new Map([
  ["shared", "postgres-shared-monthly"],
  ["dedicated", "postgres-dedicated-monthly"],
]);
const FIXTURE_KNOWN_OFFER_IDS = new Set(FIXTURE_OFFER_BY_TIER.values());
const CUSTOMER_FORBIDDEN = new Set([
  "tenantId",
  "actorId",
  "payment",
  "approval",
  "fulfillment",
  "audit",
  "paidThrough",
  "evidenceReference",
  "failureCode",
  "desiredRevision",
  "idempotencyKey",
]);
const ADMIN_FORBIDDEN = new Set([
  "license",
  "checkoutUrl",
  "secretReference",
  "connectionString",
  "stripeCustomerId",
  "stripeSessionId",
  "stripeInvoiceId",
  "stripeSubscriptionId",
  "stripePriceId",
  "providerCustomerId",
  "providerSessionId",
  "providerInvoiceId",
  "providerSubscriptionId",
  "providerPriceId",
  "providerReference",
  "rawProviderReference",
  "desiredRevision",
]);

function assertProjection(value, forbidden, label) {
  if (!value || typeof value !== "object") return;
  if (Array.isArray(value)) {
    for (const [index, child] of value.entries())
      assertProjection(child, forbidden, `${label}[${index}]`);
    return;
  }
  for (const [key, child] of Object.entries(value)) {
    assert.ok(!forbidden.has(key), `${label}.${key} is forbidden in this projection`);
    assertProjection(child, forbidden, `${label}.${key}`);
  }
}
function isUnresolvedLegacyLabel(label) {
  return (
    label === "example-order-legacy-unresolved.json" ||
    label === "example-admin-order-legacy-unresolved.json" ||
    label.startsWith("example-order-legacy-unresolved.json.") ||
    label.startsWith("example-admin-order-legacy-unresolved.json.")
  );
}
function assertOrderIdentity(order, label) {
  if (isUnresolvedLegacyLabel(label)) {
    assert.ok(
      typeof order.offerId === "string" && order.offerId.length > 0 && order.offerId.length <= 64,
      `${label} unresolved legacy order must keep its original offerId`,
    );
    assert.equal(
      FIXTURE_KNOWN_OFFER_IDS.has(order.offerId),
      false,
      `${label} unresolved legacy offerId must not be a fixture-classified offer`,
    );
    assert.equal(
      Object.hasOwn(order, "productFamilyId"),
      false,
      `${label} unresolved legacy order must omit productFamilyId instead of guessing or returning null`,
    );
    return;
  }
  assert.equal(
    order.offerId,
    FIXTURE_OFFER_BY_TIER.get(order.tier),
    `${label} order offerId must preserve the fixture offer for its tier`,
  );
  assert.equal(
    order.productFamilyId,
    "postgresql",
    `${label} order productFamilyId must be postgresql`,
  );
}
function assertCatalogFamily(offers, label) {
  for (const offer of offers) {
    assert.match(
      offer.productFamilyId,
      PRODUCT_FAMILY_PATTERN,
      `${label}.${offer.tier} productFamilyId`,
    );
    assert.equal(offer.productFamilyId, "postgresql", `${label}.${offer.tier} product family`);
    for (const addOn of offer.addOns)
      assert.equal(
        addOn.productFamilyId,
        offer.productFamilyId,
        `${label}.${offer.tier} add-on ${addOn.code} inherits its offer family`,
      );
  }
}
const catalogFixture = readJson("example-catalog.json");
assert.equal(catalogFixture.kind, "catalog");
const offers = catalogFixture.response.offers;
assert.equal(offers.length, 2, "catalog fixture has shared and dedicated offers");
const priceFor = (tier, addOnCodes) => {
  const offer = offers.find((candidate) => candidate.tier === tier);
  assert.ok(offer, `offer for tier ${tier}`);
  let amount = offer.basePrice.amountMinor;
  for (const code of addOnCodes) {
    const addOn = offer.addOns.find((candidate) => candidate.code === code);
    assert.ok(addOn, `add-on ${code} is offered for ${tier}`);
    amount += addOn.price.amountMinor;
  }
  return { amountMinor: amount, currency: offer.basePrice.currency };
};
test("tier and add-on pricing matches the published catalog", () => {
  assert.deepEqual(
    priceFor("shared", []),
    { amountMinor: 1000, currency: "USD" },
    "shared fixture price",
  );
  assert.deepEqual(
    priceFor("dedicated", ["replicaReadAccess"]),
    { amountMinor: 3500, currency: "USD" },
    "dedicated plus add-on fixture price",
  );
  assert.deepEqual(
    priceFor("dedicated", []),
    { amountMinor: 3000, currency: "USD" },
    "dedicated fixture price",
  );
});

function validateCustomerOrder(order, label) {
  assertProjection(order, CUSTOMER_FORBIDDEN, label);
  assert.ok(
    ORDER_STATUSES.includes(order.status),
    `${label} status must be one of ${ORDER_STATUSES.join(", ")}`,
  );
  assertOrderIdentity(order, label);
  assert.deepEqual(order.total, priceFor(order.tier, order.addOnCodes), `${label} order total`);
  if (order.status === "active") {
    assert.notEqual(order.license, null, `${label} active license`);
    const expiresAt = Date.parse(order.license.expiresAt);
    assert.ok(Number.isFinite(expiresAt), `${label} license expiry is valid`);
    assert.ok(expiresAt > Date.parse(order.updatedAt), `${label} active license is unexpired`);
  } else assert.equal(order.license, null, `${label} nonactive license`);
}

const CHECKOUT_EXAMPLE_NAMES = [
  "CreatedSharedCheckout",
  "CreatedDedicatedCheckout",
  "CreatedCheckoutPending",
  "PaidCheckoutReplay",
];
const PAID_REPLAY_FIXTURE = "example-checkout-replay-paid.json";
const PAID_REPLAY_INLINE_LABEL = "customer OpenAPI example PaidCheckoutReplay";

function validateCheckoutResponse(payload, label, customerSnapshots, checkoutResponses) {
  assertProjection(payload, CUSTOMER_FORBIDDEN, label);
  validateCustomerOrder(payload.order, `${label}.order`);
  customerSnapshots.push({ order: payload.order, label: `${label}.order` });
  checkoutResponses.push({ response: payload, label });
  assert.equal(
    payload.checkoutUrl === null || /^https:\/\//u.test(payload.checkoutUrl),
    true,
    `${label} checkout URL is HTTPS or null`,
  );
  if (payload.order.status !== "pendingPayment")
    assert.equal(payload.checkoutUrl, null, `${label} nonpayable checkout URL`);
}

function validateAdminOrder(order, label) {
  assertProjection(order, ADMIN_FORBIDDEN, label);
  assert.ok(
    ORDER_STATUSES.includes(order.status),
    `${label} status must be one of ${ORDER_STATUSES.join(", ")}`,
  );
  assertOrderIdentity(order, label);
  assert.deepEqual(order.total, priceFor(order.tier, order.addOnCodes), `${label} order total`);
  const updatedAt = Date.parse(order.updatedAt);
  assert.ok(Number.isFinite(updatedAt), `${label} updatedAt is valid`);
  const payment = order.payment;
  if (payment.status === "pending")
    assert.equal(payment.paidThrough, null, `${label} pending payment has no period`);
  if (payment.status === "paid") {
    assert.notEqual(payment.paidThrough, null, `${label} paid period exists`);
    assert.ok(Date.parse(payment.paidThrough) > updatedAt, `${label} paid period is current`);
  }
  const approval = order.approval;
  if (approval.status === "pending")
    assert.deepEqual(
      [approval.actorId, approval.reason, approval.occurredAt],
      [null, null, null],
      `${label} pending approval is empty`,
    );
  else {
    assert.notEqual(approval.actorId, null, `${label} decided actor`);
    assert.notEqual(approval.reason, null, `${label} decision reason`);
    assert.notEqual(approval.occurredAt, null, `${label} decision time`);
  }
  const fulfillment = order.fulfillment;
  if (fulfillment.status === "awaitingEvidence")
    assert.deepEqual(
      [
        fulfillment.placementId,
        fulfillment.evidenceReference,
        fulfillment.observedAt,
        fulfillment.failureCode,
      ],
      [null, null, null, null],
      `${label} awaiting evidence is empty`,
    );
  if (fulfillment.status === "verifying") {
    assert.notEqual(fulfillment.placementId, null, `${label} verifying placement`);
    assert.notEqual(fulfillment.evidenceReference, null, `${label} verifying evidence`);
    assert.equal(fulfillment.observedAt, null, `${label} verifying has no observation`);
    assert.ok(
      fulfillment.failureCode === null || fulfillment.failureCode === "probe_unavailable",
      `${label} verifying only permits retryable probe failure`,
    );
  }
  if (fulfillment.status === "ready") {
    assert.notEqual(fulfillment.placementId, null, `${label} ready placement`);
    assert.notEqual(fulfillment.evidenceReference, null, `${label} ready evidence`);
    assert.equal(fulfillment.failureCode, null, `${label} ready has no failure`);
    const observedAt = Date.parse(fulfillment.observedAt);
    assert.ok(Number.isFinite(observedAt), `${label} ready proof time is valid`);
    assert.ok(
      observedAt <= updatedAt && updatedAt < observedAt + 15 * 60 * 1000,
      `${label} ready proof is fresh`,
    );
  }
  if (fulfillment.status === "failed") {
    assert.notEqual(fulfillment.placementId, null, `${label} failed placement`);
    assert.notEqual(fulfillment.evidenceReference, null, `${label} failed evidence`);
    assert.ok(
      ["binding_mismatch", "capability_unavailable"].includes(fulfillment.failureCode),
      `${label} terminal fulfillment failure code`,
    );
    assert.ok(Date.parse(fulfillment.observedAt) <= updatedAt, `${label} terminal failure time`);
  }
  if (approval.status === "rejected") {
    assert.equal(order.status, "rejected", `${label} rejection is final`);
    return;
  }
  if (order.status === "rejected") {
    assert.equal(approval.status, "rejected", `${label} rejected order has final decision`);
    return;
  }
  if (order.status === "pendingPayment") {
    assert.equal(payment.status, "pending", `${label} pending payment gate`);
  }
  if (order.status === "pendingApproval") {
    assert.equal(payment.status, "paid", `${label} pending approval gate paid`);
    assert.equal(approval.status, "pending", `${label} pending approval gate decision`);
  }
  if (order.status === "pendingReadiness") {
    assert.equal(payment.status, "paid", `${label} pending readiness gate paid`);
    assert.equal(approval.status, "approved", `${label} pending readiness gate approved`);
    assert.ok(
      ["awaitingEvidence", "verifying", "ready"].includes(fulfillment.status),
      `${label} pending readiness gate proof`,
    );
  }
  if (order.status === "failed") {
    assert.equal(payment.status, "paid", `${label} failed order is paid`);
    assert.equal(approval.status, "approved", `${label} failed order is approved`);
    assert.equal(fulfillment.status, "failed", `${label} failed status has terminal fulfillment`);
  }
  if (order.status === "active") {
    assert.equal(payment.status, "paid", `${label} active gate paid`);
    assert.equal(approval.status, "approved", `${label} active gate approved`);
    assert.equal(fulfillment.status, "ready", `${label} active gate ready`);
  }
}

function assertPaidReplayCollected(collected, label) {
  const response = collected.checkoutResponses.find((entry) => entry.label === label);
  assert.ok(response, `${label} must enter checkout validation`);
  assert.ok(
    collected.customerSnapshots.some(
      ({ label: snapshotLabel }) => snapshotLabel === `${label}.order`,
    ),
    `${label}.order must enter customer snapshots for Admin evidence validation`,
  );
  return response.response;
}

function snapshots({ readFixture = readJson, customerDocument: document = customerDocument } = {}) {
  const customerSnapshots = [],
    adminSnapshots = [],
    checkoutResponses = [];
  for (const file of fs
    .readdirSync(new URL("../examples/v1/", import.meta.url))
    .filter(
      (name) =>
        name.startsWith("example-") &&
        name.endsWith(".json") &&
        !name.startsWith("example-license-"),
    )) {
    const fixture = readFixture(file);
    const label = file;
    const payload = fixture.page ?? fixture.request ?? fixture.response ?? fixture.order;
    switch (fixture.kind) {
      case "catalog":
        assertCatalogFamily(fixture.response.offers, file);
        for (const offer of fixture.response.offers) {
          assert.ok(offer.basePrice.amountMinor > 0, `${file}.${offer.tier} base price`);
          assert.ok(
            offer.basePrice.amountMinor <= SAFE_INTEGER,
            `${file}.${offer.tier} base price safe integer`,
          );
          for (const addOn of offer.addOns) {
            assert.ok(addOn.price.amountMinor > 0, `${file}.${addOn.code} add-on price`);
            assert.ok(
              addOn.price.amountMinor <= SAFE_INTEGER,
              `${file}.${addOn.code} add-on price safe integer`,
            );
          }
        }
        break;
      case "basket": {
        const { selection, revision, total } = fixture.response;
        if (selection === null) {
          assert.ok(
            Number.isInteger(revision) && revision >= 0 && revision <= MAX_UINT32,
            `${file} basket revision is uint32`,
          );
          if (file === "example-basket-empty.json")
            assert.equal(revision, 0, `${file} untouched revision`);
          else assert.ok(revision >= 1, `${file} cleared basket keeps its positive revision`);
          assert.equal(total, null, `${file} empty basket total`);
        } else {
          assert.ok(
            Number.isInteger(revision) && revision >= 1 && revision <= MAX_UINT32,
            `${file} populated basket revision is uint32`,
          );
          const offer = offers.find((candidate) => candidate.offerId === selection.offerId);
          assert.ok(offer, `${file} selected offer is offered`);
          assert.deepEqual(
            total,
            priceFor(offer.tier, selection.addOnCodes),
            `${file} basket total`,
          );
        }
        break;
      }

      case "customerOrder":
        validateCustomerOrder(fixture.order, file);
        customerSnapshots.push({ order: fixture.order, label });
        break;
      case "adminOrder":
        validateAdminOrder(fixture.order, file);
        adminSnapshots.push({ order: fixture.order, label });
        break;
      case "decisionRequest":
        assert.equal(payload.reason, payload.reason.trim(), `${label} reason is trimmed`);
        assert.ok(payload.reason.length <= 512, `${label} reason length`);

        break;
      case "placementEvidenceRequest":
        assert.match(payload.placementId, UUID, `${label} placement UUID`);
        assert.equal(
          payload.evidenceReference,
          payload.evidenceReference.trim(),
          `${label} evidence is trimmed`,
        );
        assert.ok(payload.evidenceReference.length <= 512, `${label} evidence length`);

        break;
      case "checkoutCreated":
        validateCheckoutResponse(payload, label, customerSnapshots, checkoutResponses);
        break;
      case "orderPage":
      case "adminOrderPage": {
        const customerPlane = fixture.kind === "orderPage";
        const snapshots = customerPlane ? customerSnapshots : adminSnapshots;
        assertProjection(payload, customerPlane ? CUSTOMER_FORBIDDEN : ADMIN_FORBIDDEN, label);
        assert.ok(
          typeof payload.nextCursor === "string" || payload.nextCursor === null,
          `${label} cursor is string or null`,
        );
        const ids = payload.items.map(({ orderId }) => orderId);
        assert.equal(new Set(ids).size, ids.length, `${label} duplicate orderId`);
        let previous;
        for (const [index, order] of payload.items.entries()) {
          const itemLabel = `${label}.items[${index}]`;
          (customerPlane ? validateCustomerOrder : validateAdminOrder)(order, itemLabel);
          const updatedAt = Date.parse(order.updatedAt);
          assert.ok(Number.isFinite(updatedAt), `${itemLabel} updatedAt is valid`);
          if (previous)
            assert.ok(
              previous.updatedAt > updatedAt ||
                (previous.updatedAt === updatedAt && previous.orderId < order.orderId),
              `${itemLabel} page order updatedAt desc, orderId asc`,
            );
          previous = { updatedAt, orderId: order.orderId };
          snapshots.push({ order, label: itemLabel });
        }

        break;
      }
      case "adminOrganizationSearch":
        assertProjection(fixture.page, ADMIN_FORBIDDEN, label);
        break;
      case "adminWorkspace":
      case "adminOrderLookup":
      case "adminOrderLookupNoMatch":
        assertProjection(fixture.response, ADMIN_FORBIDDEN, label);
        break;
      case "adminQueuePage":
        assertProjection(fixture.page, ADMIN_FORBIDDEN, label);
        break;
      case "problemCatalog":
        break;
      default:
        assert.fail(`Unrecognized HTTP example ${file}`);
    }
  }
  for (const name of CHECKOUT_EXAMPLE_NAMES) {
    const example = document.components?.examples?.[name];
    assert.ok(
      example && typeof example === "object" && Object.hasOwn(example, "value"),
      `customer OpenAPI example ${name} must define an inline value`,
    );
    validateCheckoutResponse(
      example.value,
      `customer OpenAPI example ${name}`,
      customerSnapshots,
      checkoutResponses,
    );
  }
  const paidReplayFixture = readFixture(PAID_REPLAY_FIXTURE);
  assert.equal(
    paidReplayFixture.kind,
    "checkoutCreated",
    `${PAID_REPLAY_FIXTURE} must remain classified as checkoutCreated`,
  );
  const collected = { customerSnapshots, adminSnapshots, checkoutResponses };
  assertPaidReplayCollected(collected, PAID_REPLAY_FIXTURE);
  assertPaidReplayCollected(collected, PAID_REPLAY_INLINE_LABEL);
  return collected;
}
test("basket, checkout, order and Admin examples respect fulfillment gates", () => {
  snapshots();
  // Branch coverage for the states the consumer sign-off named explicitly.
  assert.equal(
    readJson("example-checkout-pending.json").response.checkoutUrl,
    null,
    "the contract keeps an example for an order whose checkout is not yet available",
  );
  assert.equal(
    readJson("example-admin-order-approval-pending.json").order.approval.status,
    "pending",
    "the patient-admin queue state has a pending-approval example",
  );
  assert.equal(
    readJson("example-order-rejected.json").order.status,
    "rejected",
    "the customer rejection state has an example",
  );
  const failedFulfillment = readJson("example-admin-order-failed.json").order.fulfillment;
  assert.equal(failedFulfillment.status, "failed", "the failed fulfillment state has an example");
  assert.equal(failedFulfillment.failureCode, "binding_mismatch", "failed fulfillment sets a code");
});

test("a paid replay keeps its original order, subscription and fresh Admin evidence", () => {
  const collected = snapshots();
  const { customerSnapshots, adminSnapshots } = collected;
  const paidReplayFixture = readJson(PAID_REPLAY_FIXTURE);
  const firstCreatedOrder = readJson("example-checkout-created-shared.json").response.order;
  const paidReplayLabels = [PAID_REPLAY_FIXTURE, PAID_REPLAY_INLINE_LABEL];
  for (const label of paidReplayLabels) {
    const response = assertPaidReplayCollected(collected, label);
    assert.equal(
      response.order.orderId,
      firstCreatedOrder.orderId,
      `${label} shared replay order binding`,
    );
    assert.equal(
      response.order.subscriptionId,
      firstCreatedOrder.subscriptionId,
      `${label} shared replay subscription binding`,
    );
    assert.notEqual(
      response.order.status,
      "pendingPayment",
      `${label} shared PaidCheckoutReplay must be paid, not pendingPayment`,
    );
    assert.equal(response.checkoutUrl, null, `${label} shared PaidCheckoutReplay is nonpayable`);
  }
  // Optional fixture-only expectation: pendingReadiness itself says nothing about proof readiness.
  const { expectReadyPlacement } = paidReplayFixture;
  if (expectReadyPlacement !== undefined)
    assert.equal(
      expectReadyPlacement,
      true,
      "paid replay expectReadyPlacement must be true when set",
    );

  const paidReplayOrderLabels = new Set(paidReplayLabels.map((label) => `${label}.order`));
  for (const { order: customerOrder, label } of customerSnapshots) {
    const active = customerOrder.status === "active";
    const paidReplay = paidReplayOrderLabels.has(label);
    const grantPendingReplay = expectReadyPlacement === true && paidReplay;
    if (grantPendingReplay)
      assert.equal(
        customerOrder.status,
        "pendingReadiness",
        `${label} explicit grant-pending replay status`,
      );
    if (!active && !paidReplay) continue;

    const sameInstantAdmin = adminSnapshots.filter(
      ({ order }) =>
        order.orderId === customerOrder.orderId && order.updatedAt === customerOrder.updatedAt,
    );
    for (const { order, label: adminLabel } of sameInstantAdmin.slice(1))
      assertAdminEvidenceAgreement(order, sameInstantAdmin[0].order, adminLabel);
    const requiresReadyGrant = active || grantPendingReplay;
    const evidence = sameInstantAdmin.find(
      ({ order }) =>
        order.subscriptionId === customerOrder.subscriptionId &&
        order.revision === customerOrder.revision &&
        order.status === customerOrder.status &&
        order.payment.status === "paid" &&
        (!requiresReadyGrant ||
          (order.approval.status === "approved" && order.fulfillment.status === "ready")),
    );
    const requirement = active
      ? "active grant"
      : grantPendingReplay
        ? "ready grant-pending evidence"
        : "paid replay evidence";
    assert.ok(evidence, `${label} requires same-snapshot Admin ${requirement}`);
    const { order } = evidence;
    assert.equal(order.tier, customerOrder.tier, `${label} tier binding`);
    assert.deepEqual(order.addOnCodes, customerOrder.addOnCodes, `${label} add-on binding`);
    assert.deepEqual(order.total, customerOrder.total, `${label} total binding`);
    const observedAt = Date.parse(order.fulfillment.observedAt);
    const updatedAt = Date.parse(customerOrder.updatedAt);
    const paidThrough = Date.parse(order.payment.paidThrough);
    assert.ok(
      order.payment.status === "paid" && paidThrough > updatedAt,
      `${label} current paid period`,
    );
    if (requiresReadyGrant)
      assert.ok(
        observedAt <= updatedAt && updatedAt < observedAt + 15 * 60 * 1000,
        `${label} fresh proof`,
      );
    if (!active) continue;
    const expectedExpiry = Math.min(paidThrough, observedAt + 15 * 60 * 1000);
    assert.equal(
      Date.parse(customerOrder.license.expiresAt),
      expectedExpiry,
      `${label} order license expiry clamp`,
    );
    assert.ok(
      Date.parse(customerOrder.license.expiresAt) > updatedAt,
      `${label} license unexpired`,
    );
  }
});

test("a misclassified paid replay fixture cannot skip checkout and Admin evidence collection", () => {
  const paidReplayFixture = readJson(PAID_REPLAY_FIXTURE);
  const misclassified = { ...paidReplayFixture, kind: "problemCatalog" };
  assert.throws(
    () =>
      snapshots({
        readFixture: (file) => (file === PAID_REPLAY_FIXTURE ? misclassified : readJson(file)),
      }),
    /example-checkout-replay-paid\.json must remain classified as checkoutCreated/u,
  );
});

test("inline CreatedDedicatedCheckout example keeps semantic checkout total checks", () => {
  const mutated = structuredClone(customerDocument);
  mutated.components.examples.CreatedDedicatedCheckout.value.order.total.amountMinor = 3501;
  assert.throws(
    () => snapshots({ customerDocument: mutated }),
    /customer OpenAPI example CreatedDedicatedCheckout\.order order total/u,
  );
});

const adminEvidenceFields = {
  payment: ["status", "paidThrough"],
  approval: ["status", "actorId", "reason", "occurredAt"],
  fulfillment: ["status", "placementId", "evidenceReference", "observedAt", "failureCode"],
};
function assertAdminEvidenceAgreement(order, reference, label) {
  for (const [field, keys] of Object.entries(adminEvidenceFields))
    for (const key of keys)
      assert.deepEqual(
        order[field][key],
        reference[field][key],
        `${label} same-snapshot ${field} agreement (${key})`,
      );
}

test("history preserves order facts, same-instant projections and increasing revisions", () => {
  const { customerSnapshots, adminSnapshots } = snapshots();
  for (const orderId of new Set(adminSnapshots.map(({ order }) => order.orderId))) {
    const customerHistory = customerSnapshots.filter(({ order }) => order.orderId === orderId);
    const adminHistory = adminSnapshots.filter(({ order }) => order.orderId === orderId);
    assert.ok(
      customerHistory.length > 0,
      `${orderId} Admin fixture has a matching customer fixture`,
    );
    const byInstant = new Map();
    for (const [plane, snapshots] of [
      ["customer", customerHistory],
      ["admin", adminHistory],
    ])
      for (const snapshot of snapshots) {
        const { order, label } = snapshot;
        const timestamp = Date.parse(order.updatedAt);
        assert.ok(Number.isFinite(timestamp), `${label} updatedAt is valid`);
        const entry = byInstant.get(timestamp) ?? { orderId, timestamp, customer: [], admin: [] };
        entry[plane].push(snapshot);
        byInstant.set(timestamp, entry);
      }
    const history = [...byInstant.values()].sort((a, b) => a.timestamp - b.timestamp);
    const immutableReference = history[0]?.customer[0]?.order ?? history[0]?.admin[0]?.order;
    assert.ok(immutableReference, `${orderId} has a historical snapshot`);
    for (const { order, label } of [...customerHistory, ...adminHistory])
      for (const field of [
        "subscriptionId",
        "offerId",
        "productFamilyId",
        "tier",
        "addOnCodes",
        "total",
        "createdAt",
      ])
        assert.deepEqual(
          order[field],
          immutableReference[field],
          `${label} immutable ${field} binding`,
        );
    for (let index = 0; index < history.length; index++) {
      const current = history[index];
      assert.ok(
        current.customer.length || current.admin.length,
        `${orderId} snapshot group is nonempty`,
      );
      const records = [...current.customer, ...current.admin];
      const reference = records[0].order;
      for (const { order, label } of records.slice(1)) {
        for (const field of [
          "orderId",
          "subscriptionId",
          "offerId",
          "productFamilyId",
          "tier",
          "addOnCodes",
          "total",
          "createdAt",
        ])
          assert.deepEqual(order[field], reference[field], `${label} immutable ${field} binding`);
        assert.equal(
          order.updatedAt,
          reference.updatedAt,
          `${label} same-instant updatedAt binding`,
        );
        if (current.customer.length && current.admin.length) {
          assert.equal(order.status, reference.status, `${label} same-instant status`);
          assert.equal(order.revision, reference.revision, `${label} same-instant revision`);
        }
        if ("license" in order && "license" in reference)
          assert.deepEqual(
            order.license,
            reference.license,
            `${label} same-instant license binding`,
          );
        if ("payment" in order && "payment" in reference)
          assertAdminEvidenceAgreement(order, reference, label);
        if ("audit" in order && "audit" in reference)
          assert.deepEqual(order.audit, reference.audit, `${label} same-instant audit binding`);
      }
      for (const plane of ["customer", "admin"])
        for (const { order, label } of current[plane].slice(1)) {
          const baseline = current[plane][0].order;
          for (const field of [
            "orderId",
            "subscriptionId",
            "offerId",
            "productFamilyId",
            "tier",
            "total",
            "createdAt",
            "updatedAt",
            "status",
            "revision",
          ])
            assert.deepEqual(order[field], baseline[field], `${label} same-plane ${field}`);
          assert.deepEqual(order.addOnCodes, baseline.addOnCodes, `${label} same-plane add-ons`);
        }
      if (index > 0)
        assert.ok(
          reference.revision >
            history[index - 1].customer.concat(history[index - 1].admin)[0].order.revision,
          `${orderId} historical revision increases`,
        );
    }
  }
});

test("Admin examples reject contradictory payment, placement and approval evidence", () => {
  const active = readJson("example-admin-order-shared-ready.json").order;
  for (const [field, mutate] of [
    [
      "payment",
      (order) => {
        order.payment.status = "pending";
      },
    ],
    [
      "approval",
      (order) => {
        order.approval.status = "rejected";
      },
    ],
    [
      "fulfillment",
      (order) => {
        order.fulfillment.observedAt = new Date(
          Date.parse(order.updatedAt) - 15 * 60 * 1000,
        ).toISOString();
      },
    ],
    [
      "total",
      (order) => {
        order.total.amountMinor += 1;
      },
    ],
    [
      "internal license",
      (order) => {
        order.license = {};
      },
    ],
  ]) {
    const invalid = structuredClone(active);
    mutate(invalid);
    assert.throws(() => validateAdminOrder(invalid, field), assert.AssertionError, field);
  }
});
test("customer examples cannot expose staff fields or omit an active license", () => {
  const active = readJson("example-order-shared-active.json").order;
  for (const change of [
    { license: null },
    { payment: {} },
    { desiredRevision: 3 },
    { tenantId: "another" },
  ]) {
    assert.throws(
      () => validateCustomerOrder({ ...active, ...change }, "customer"),
      assert.AssertionError,
    );
  }
});

test("product-family catalog and legacy order invariants reject guessed identity", () => {
  const mismatchedCatalog = structuredClone(offers);
  mismatchedCatalog[1].addOns[0].productFamilyId = "other-family";
  assert.throws(
    () => assertCatalogFamily(mismatchedCatalog, "mutated catalog"),
    /dedicated add-on replicaReadAccess inherits its offer family/u,
  );
  const invalidCatalog = structuredClone(offers);
  invalidCatalog[0].productFamilyId = "PostgreSQL";
  assert.throws(() => assertCatalogFamily(invalidCatalog, "mutated catalog"), /productFamilyId/u);

  const legacyCustomer = readJson("example-order-legacy-unresolved.json").order;
  assert.throws(
    () =>
      validateCustomerOrder(
        { ...legacyCustomer, productFamilyId: "postgresql" },
        "example-order-legacy-unresolved.json",
      ),
    /unresolved legacy order must omit productFamilyId/u,
  );
  const legacyAdmin = readJson("example-admin-order-legacy-unresolved.json").order;
  assert.throws(
    () =>
      validateAdminOrder(
        { ...legacyAdmin, productFamilyId: null },
        "example-admin-order-legacy-unresolved.json",
      ),
    /unresolved legacy order must omit productFamilyId/u,
  );
});
