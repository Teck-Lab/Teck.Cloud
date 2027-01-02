import assert from "node:assert/strict";
import fs from "node:fs";
import test from "node:test";
import { parse } from "yaml";

const customer = parse(
  fs.readFileSync(new URL("v1/customer.openapi.yaml", import.meta.url), "utf8"),
);
const admin = parse(fs.readFileSync(new URL("v1/admin.openapi.yaml", import.meta.url), "utf8"));
const readJson = (file) =>
  JSON.parse(fs.readFileSync(new URL(`../examples/v1/${file}`, import.meta.url), "utf8"));

import Ajv2020 from "ajv/dist/2020.js";
import addFormats from "ajv-formats";

const PROBLEM_CODES = new Map([
  ["invalid_request", 400],
  ["unauthenticated", 401],
  ["forbidden", 403],
  ["not_found", 404],
  ["idempotency_conflict", 409],
  ["stale_revision", 409],
  ["invalid_transition", 409],
  ["unsupported_option", 422],
  ["dependency_unavailable", 503],
]);
function fixturePayload(fixture) {
  if (
    ["checkoutCreated", "adminWorkspace", "adminOrderLookup", "adminOrderLookupNoMatch"].includes(
      fixture.kind,
    )
  )
    return fixture.response;
  if (["adminOrganizationSearch", "adminQueuePage"].includes(fixture.kind)) return fixture.page;
  return fixture[Object.keys(fixture).find((key) => key !== "kind")];
}
const fixtureExample = new Map([
  ["example-catalog.json", [customer, "Catalog"]],
  ["example-basket-empty.json", [customer, "EmptyBasket"]],
  ["example-basket-cleared.json", [customer, "ClearedBasket"]],
  ["example-basket-dedicated.json", [customer, "DedicatedBasket"]],
  ["example-checkout-created-shared.json", [customer, "CreatedSharedCheckout"]],
  ["example-checkout-pending.json", [customer, "CreatedCheckoutPending"]],
  ["example-checkout-replay-paid.json", [customer, "PaidCheckoutReplay"]],
  ["example-orders-page.json", [customer, "OrdersPage"]],
  ["example-order-payment-pending.json", [customer, "PaymentPendingOrder"]],
  ["example-order-shared-active.json", [customer, "SharedActiveOrder"]],
  ["example-order-dedicated-active.json", [customer, "DedicatedActiveOrder"]],
  ["example-order-grant-pending.json", [customer, "GrantPendingOrder"]],
  ["example-order-probe-retrying.json", [customer, "RetryPendingOrder"]],
  ["example-order-readiness-failed.json", [customer, "ReadinessFailedOrder"]],
  ["example-order-pending-approval.json", [customer, "PendingApprovalOrder"]],
  ["example-order-approval-only.json", [customer, "ApprovalOnlyOrder"]],
  ["example-order-rejected.json", [customer, "RejectedOrder"]],
  ["example-order-legacy-unresolved.json", [customer, "LegacyUnresolvedOrder"]],
  ["example-admin-orders-page.json", [admin, "AdminOrdersPage"]],
  ["example-admin-organization-search.json", [admin, "OrganizationSearchMixedCase"]],
  ["example-admin-order-lookup.json", [admin, "OrderLookupOrganization"]],
  ["example-admin-order-lookup-no-match.json", [admin, "NotFoundProblem"]],
  ["example-admin-workspace-empty.json", [admin, "AdminWorkspaceEmpty"]],
  ["example-admin-workspace-recent.json", [admin, "AdminWorkspaceRecent"]],
  ["example-admin-work-queue-first.json", [admin, "AdminWorkQueueFirstPage"]],
  ["example-admin-work-queue-next.json", [admin, "AdminWorkQueueNextPage"]],
  ["example-admin-work-queue-outcomes.json", [admin, "AdminWorkQueueOutcomes"]],
  ["example-admin-order-approved.json", [admin, "AdminOrderApproved"]],
  ["example-admin-order-verifying.json", [admin, "AdminOrderVerifying"]],
  ["example-admin-order-ready.json", [admin, "AdminOrderReady"]],
  ["example-admin-order-shared-ready.json", [admin, "AdminOrderSharedReady"]],
  ["example-admin-order-grant-pending.json", [admin, "AdminOrderGrantPending"]],
  ["example-admin-order-probe-retrying.json", [admin, "AdminOrderProbeRetrying"]],
  ["example-admin-order-approval-pending.json", [admin, "AdminOrderApprovalPending"]],
  ["example-admin-order-failed.json", [admin, "AdminOrderFailed"]],
  ["example-admin-order-rejected.json", [admin, "AdminOrderRejected"]],
  ["example-admin-order-legacy-unresolved.json", [admin, "AdminOrderLegacyUnresolved"]],
  ["example-admin-decision-approve.json", [admin, "ApproveDecision"]],
  ["example-admin-decision-reject.json", [admin, "RejectDecision"]],
  ["example-admin-placement-evidence.json", [admin, "RecordPlacementEvidence"]],
]);

test("every HTTP snapshot has a corresponding published example", () => {
  const fixtureFiles = fs
    .readdirSync(new URL("../examples/v1/", import.meta.url))
    .filter(
      (file) =>
        file.startsWith("example-") &&
        file.endsWith(".json") &&
        !file.startsWith("example-license-") &&
        file !== "example-problems.json",
    );
  assert.deepEqual(new Set(fixtureFiles), new Set(fixtureExample.keys()));
  for (const [file, [document, exampleName]] of fixtureExample) {
    assert.ok(fixtureFiles.includes(file), `mapped fixture ${file} exists`);
    const fixture = readJson(file);
    assert.deepEqual(
      fixturePayload(fixture),
      document.components.examples[exampleName].value,
      `${file} matches OpenAPI example ${exampleName}`,
    );
  }
});
const ajv = addFormats(new Ajv2020({ strictSchema: false, ownProperties: true }));
function schema(doc, name) {
  return ajv.compile({
    components: { schemas: doc.components.schemas },
    $ref: `#/components/schemas/${name}`,
  });
}
test("every public problem has a safe example with its declared status", () => {
  const valid = schema(customer, "Problem");
  const problemFixture = readJson("example-problems.json");
  assert.equal(problemFixture.kind, "problemCatalog");
  assert.equal(problemFixture.examples.length, PROBLEM_CODES.size, "one fixture per error class");
  for (const problem of problemFixture.examples) {
    assert.ok(valid(problem), ajv.errorsText(valid.errors));
    assert.equal(problem.status, PROBLEM_CODES.get(problem.code), `${problem.code} status mapping`);
    assert.doesNotMatch(problem.detail ?? "", /[\r\n]|Exception|\bat [A-Z][\w.]+\b/);
  }
  assert.deepEqual(
    new Set(problemFixture.examples.map(({ code }) => code)),
    new Set(PROBLEM_CODES.keys()),
  );
});
test("customer scope and staff readiness cannot be supplied by callers", () => {
  const create = schema(customer, "CreateOrderRequest");
  const placement = schema(admin, "PlacementEvidenceRequest");
  const request = customer.components.examples.CreateSharedOrder.value;
  const evidence = admin.components.examples.RecordPlacementEvidence.value;
  assert.ok(create(request));
  assert.ok(placement(evidence));
  assert.equal(create({ ...request, tenantId: "3f0f0f6e-6b1a-4d1e-9f4a-1c2b3d4e5f60" }), false);
  assert.equal(placement({ ...evidence, ready: true }), false);
});
test("unmounted customer examples conform to CustomerOrder", () => {
  const valid = schema(customer, "CustomerOrder");
  for (const name of [
    "GrantPendingOrder",
    "RetryPendingOrder",
    "PendingApprovalOrder",
    "ApprovalOnlyOrder",
  ]) {
    assert.ok(valid(customer.components.examples[name].value), ajv.errorsText(valid.errors));
  }
});
test("product-family additions keep old payloads valid and reject bad values", () => {
  const customerOrder = schema(customer, "CustomerOrder");
  const createOrderResponse = schema(customer, "CreateOrderResponse");
  const adminOrder = schema(admin, "AdminOrder");
  const catalogResponse = schema(customer, "CatalogResponse");
  const createOrderRequest = schema(customer, "CreateOrderRequest");
  const oldCustomerOrder = structuredClone(customer.components.examples.SharedActiveOrder.value);
  delete oldCustomerOrder.offerId;
  delete oldCustomerOrder.productFamilyId;
  assert.ok(
    customerOrder(oldCustomerOrder),
    "an old CustomerOrder payload without the optional fields still validates",
  );
  assert.ok(
    createOrderResponse({ order: oldCustomerOrder, checkoutUrl: null }),
    "an old checkout payload without the optional order fields still validates",
  );
  const oldAdminOrder = structuredClone(admin.components.examples.AdminOrderApproved.value);
  delete oldAdminOrder.offerId;
  delete oldAdminOrder.productFamilyId;
  assert.ok(
    adminOrder(oldAdminOrder),
    "an old AdminOrder payload without the optional fields still validates",
  );
  const oldOffer = {
    offerId: "postgres-shared-monthly",
    tier: "shared",
    displayName: "Shared PostgreSQL",
    basePrice: { amountMinor: 1000, currency: "USD" },
    addOns: [
      {
        code: "replicaReadAccess",
        displayName: "Read replica access",
        price: { amountMinor: 500, currency: "USD" },
      },
    ],
  };
  assert.ok(
    catalogResponse({ offers: [oldOffer] }),
    "an old catalog payload without productFamilyId still validates",
  );
  assert.ok(
    adminOrder({
      ...oldAdminOrder,
      offerId: "postgres-shared-monthly",
      productFamilyId: "postgresql",
    }),
    "a new AdminOrder payload with original offer and family validates",
  );
  for (const [label, value] of [
    ["uppercase family", "PostgreSQL"],
    ["underscore family", "postgres_ql"],
    ["overlong family", `a${"b".repeat(64)}`],
    ["null family", null],
  ]) {
    assert.equal(
      customerOrder({ ...oldCustomerOrder, productFamilyId: value }),
      false,
      `${label} is rejected by the productFamilyId contract`,
    );
    assert.match(ajv.errorsText(customerOrder.errors), /productFamilyId/u);
  }
  for (const [label, value] of [
    ["empty offerId", ""],
    ["overlong offerId", "o".repeat(65)],
  ]) {
    assert.equal(
      customerOrder({ ...oldCustomerOrder, offerId: value }),
      false,
      `${label} is rejected by the offerId contract`,
    );
    assert.match(ajv.errorsText(customerOrder.errors), /offerId/u);
  }
  assert.equal(
    createOrderRequest({ basketRevision: 1, productFamilyId: "postgresql" }),
    false,
    "customer order requests cannot supply productFamilyId",
  );
});
test("invalid product-family values and legacy unresolved fixtures are explicit", () => {
  const offerSchema = schema(customer, "Offer");
  const offer = structuredClone(readJson("example-catalog.json").response.offers[0]);
  assert.ok(offerSchema(offer), ajv.errorsText(offerSchema.errors));
  offer.productFamilyId = "PostgreSQL";
  assert.equal(offerSchema(offer), false, "invalid catalog productFamilyId is rejected");
  assert.match(ajv.errorsText(offerSchema.errors), /productFamilyId/u);

  const orderSchema = schema(customer, "CustomerOrder");
  const order = structuredClone(readJson("example-order-shared-active.json").order);
  order.productFamilyId = null;
  assert.equal(orderSchema(order), false, "null order productFamilyId is rejected");
  assert.match(ajv.errorsText(orderSchema.errors), /productFamilyId/u);

  const legacyCases = [
    ["example-order-legacy-unresolved.json", customer, "CustomerOrder"],
    ["example-admin-order-legacy-unresolved.json", admin, "AdminOrder"],
  ];
  for (const [file, document, schemaName] of legacyCases) {
    const legacyOrder = readJson(file).order;
    assert.equal(legacyOrder.offerId, "postgres-shared-annual");
    assert.equal(Object.hasOwn(legacyOrder, "productFamilyId"), false);
    const valid = schema(document, schemaName);
    assert.ok(valid(legacyOrder), `${file}: ${ajv.errorsText(valid.errors)}`);
  }
});
