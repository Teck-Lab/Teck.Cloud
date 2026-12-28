import assert from "node:assert/strict";
import fs from "node:fs";
import test from "node:test";

const readJson = (file) =>
  JSON.parse(fs.readFileSync(new URL(`../examples/v1/${file}`, import.meta.url), "utf8"));

import Ajv2020 from "ajv/dist/2020.js";
import addFormats from "ajv-formats";

import { parse } from "yaml";

const openApi = parse(fs.readFileSync(new URL("v1/openapi.yaml", import.meta.url), "utf8"));
const ajv = addFormats(new Ajv2020({ strictSchema: false, ownProperties: true }));
ajv.addSchema({ components: { schemas: openApi.components.schemas } }, "gateway");
function assertMatches({ $ref }, value, label) {
  assert.ok(ajv.validate(`gateway${$ref}`, value), `${label}: ${ajv.errorsText()}`);
}
test("the published v1 operations require permission and forbid deletion", () => {
  assert.equal(openApi.openapi, "3.1.0", "OpenAPI must use 3.1.0");
  assert.equal(openApi.info.version, "1.0.0", "contract must be versioned 1.0.0");
  assert.ok(Object.keys(openApi.paths).length > 0, "OpenAPI must define routes");
  const operations = Object.values(openApi.paths).flatMap((pathItem) =>
    Object.values(pathItem).filter(
      (operation) => operation && typeof operation === "object" && operation.operationId,
    ),
  );
  const operationIds = operations.map((operation) => operation.operationId);
  assert.equal(
    new Set(operationIds).size,
    operationIds.length,
    "operationId values must be unique",
  );
  for (const operation of operations) {
    assert.ok(operation.responses, `${operation.operationId} must define responses`);
    assert.ok(
      operation["x-required-permission"],
      `${operation.operationId} must define a required permission`,
    );
  }

  const requiredRoutes = [
    "GET /v1/dedicated-database/offerings",
    "GET /v1/dedicated-database/options",
    "GET /v1/dedicated-database/orders",
    "POST /v1/dedicated-database/orders",
    "GET /v1/dedicated-database/orders/{orderId}",
    "GET /v1/dedicated-database/operations/{operationId}",
    "GET /v1/admin/dedicated-database/orders",
    "GET /v1/admin/dedicated-database/orders/{orderId}",
    "GET /v1/admin/dedicated-database/orders/{orderId}/diagnostics",
    "POST /v1/admin/dedicated-database/orders/{orderId}/actions/retry",
    "POST /v1/admin/dedicated-database/orders/{orderId}/actions/restore",
    "POST /v1/admin/dedicated-database/orders/{orderId}/actions/hold",
    "POST /v1/admin/dedicated-database/orders/{orderId}/actions/refund",
    "GET /v1/admin/dedicated-database/operations/{operationId}",
  ];
  for (const methodRoute of requiredRoutes) {
    const [method, route] = methodRoute.split(" ");
    assert.ok(
      openApi.paths[route]?.[method.toLowerCase()],
      `missing required operation ${methodRoute}`,
    );
  }
  for (const [route, pathItem] of Object.entries(openApi.paths)) {
    assert.doesNotMatch(
      route,
      /(^|\/)(delete|purge)(\/|$)/i,
      `forbidden delete/purge route ${route}`,
    );
    for (const method of Object.keys(pathItem))
      assert.notEqual(method.toLowerCase(), "delete", `delete method forbidden on ${route}`);
  }
});

test("orders accept additive responses but reject caller-supplied tenant scope", () => {
  for (const name of ["CustomerOrder", "OperationSnapshot", "AdminOrder", "Problem"]) {
    assert.notEqual(
      openApi.components.schemas[name].additionalProperties,
      false,
      `${name} must allow additive v1 response fields`,
    );
  }
  const forwardCompatibleOrder = {
    orderId: "ord_compat_probe",
    status: "futureServerState",
    paymentStatus: "futurePaymentState",
    offeringId: "off_demo",
    optionId: "opt_demo",
    priceSnapshot: {
      amountMinor: 1,
      currency: "EUR",
      interval: "month",
      capturedAt: "2026-11-20T12:00:00Z",
    },
    createdAt: "2026-11-20T12:00:00Z",
    updatedAt: "2026-11-20T12:00:00Z",
    placementSummary: null,
    entitlementSummary: null,
    futureResponseField: { safe: true },
  };
  assertMatches(
    { $ref: "#/components/schemas/CustomerOrder" },
    forwardCompatibleOrder,
    "v1 additive/unknown-enum compatibility probe",
  );

  const body = { offeringId: "off_demo", optionId: "opt_demo" };
  const validate = ajv.getSchema("gateway#/components/schemas/CreateOrderRequest");
  assert.ok(validate(body), ajv.errorsText(validate.errors));
  assert.equal(validate({ ...body, tenantId: "ten_other" }), false);
});

test("offering examples match their launch-tier replica and recovery capabilities", () => {
  const catalogExamples = [
    ["example-offerings-dedicated-database.json", "dedicatedDatabase"],
    ["example-offerings-dedicated-cluster.json", "dedicatedCluster"],
  ];
  const catalogItems = [];
  for (const [fileName, expectedKind] of catalogExamples) {
    const catalog = readJson(fileName);
    assertMatches({ $ref: "#/components/schemas/OfferingCatalogResponse" }, catalog, fileName);
    assert.equal(catalog.items.length, 1, `${fileName} has one tier fixture`);
    const [offering] = catalog.items;
    const routeExample =
      openApi.paths["/v1/dedicated-database/offerings"].get.responses["200"].content[
        "application/json"
      ].examples[expectedKind]?.value;
    assert.ok(routeExample, `OpenAPI must publish the ${expectedKind} catalog example`);
    assertMatches(
      { $ref: "#/components/schemas/OfferingCatalogResponse" },
      routeExample,
      `${expectedKind} OpenAPI example`,
    );
    assert.deepEqual(routeExample, catalog, `${expectedKind} OpenAPI example matches its fixture`);
    assert.ok(offering.includedCapabilities, `${fileName} describes included capabilities`);
    assert.ok(
      Array.isArray(offering.selectableEntitlements),
      `${fileName} separates selectable entitlements`,
    );
    assert.equal(offering.includedCapabilities.backupRecovery.backups, null);
    assert.equal(offering.includedCapabilities.backupRecovery.physicalPitr, null);
    assert.equal(offering.includedCapabilities.backupRecovery.retentionDays, null);
    assert.ok(
      !offering.selectableEntitlements.some(({ capability }) =>
        ["restore", "backupRetention"].includes(capability),
      ),
    );
    if (expectedKind === "dedicatedDatabase") {
      assert.equal(offering.includedCapabilities.replicas.dedicated, false);
      assert.equal(offering.includedCapabilities.replicas.reservedCapacity, false);
      assert.equal(offering.includedCapabilities.backupRecovery.recoveryScope, "unconfirmed");
    } else {
      assert.equal(offering.includedCapabilities.replicas.dedicated, true);
      assert.equal(offering.includedCapabilities.replicas.reservedCapacity, true);
      assert.equal(offering.includedCapabilities.backupRecovery.recoveryScope, "unconfirmed");
    }
    catalogItems.push(...catalog.items);
  }
  assertMatches(
    { $ref: "#/components/schemas/OfferingCatalogResponse" },
    { items: catalogItems },
    "combined offering catalog",
  );
});

test("operation progress and payment examples agree with published snapshots", () => {
  const snapshots = {
    MigrationProgress: "example-migration-progress.json",
    OperationComplete: "example-operation-complete.json",
  };

  for (const [name, file] of Object.entries(snapshots)) {
    assert.deepEqual(
      openApi.components.examples[name].value,
      readJson(file).snapshot,
      `${name} must match ${file}`,
    );
  }
  const pending = readJson("example-payment-pending.json");
  assertMatches({ $ref: "#/components/schemas/CustomerOrder" }, pending.order, "payment pending");
  assert.equal(pending.order.status, "paymentPending");
  assert.equal(pending.order.paymentStatus, "pending");
  assert.match(pending.order.priceSnapshot.capturedAt, /Z$/, "payment price snapshot uses UTC");

  for (const file of [...Object.values(snapshots), "example-manual-exception.json"]) {
    const example = readJson(file);
    const snapshotSchema =
      file === "example-manual-exception.json" ? "AdminOperationSnapshot" : "OperationSnapshot";
    assert.equal(
      example.kind,
      file === "example-manual-exception.json" ? "adminOperationSnapshot" : "operationSnapshot",
    );
    assertMatches({ $ref: `#/components/schemas/${snapshotSchema}` }, example.snapshot, file);
    assert.equal(
      example.snapshot.steps.length,
      example.snapshot.requiredStepCount,
      `${file} must preserve its frozen denominator`,
    );
    assert.equal(
      example.snapshot.steps.filter((step) => step.status === "succeeded").length,
      example.snapshot.succeededStepCount,
      `${file} success count mismatch`,
    );
    assert.equal(
      example.snapshot.steps.filter((step) => step.status === "failed").length,
      example.snapshot.failedStepCount,
      `${file} failure count mismatch`,
    );
  }
  const progress = readJson("example-migration-progress.json");
  assert.equal(progress.snapshot.requiredStepCount, 10);
  assert.equal(progress.snapshot.succeededStepCount, 3);
  assert.equal(progress.snapshot.failedStepCount, 1);

  const manualException = readJson("example-manual-exception.json");
  assert.equal(
    manualException.snapshot.manualException.activationRequired,
    true,
    "manual exception retains activation gate",
  );
  assert.equal(
    manualException.snapshot.manualException.activatedAt,
    null,
    "example does not imply activation authorization",
  );

  const problemFixture = readJson("example-problems.json");
  for (const problem of problemFixture.examples)
    assertMatches({ $ref: "#/components/schemas/Problem" }, problem, "problem fixture");
});
