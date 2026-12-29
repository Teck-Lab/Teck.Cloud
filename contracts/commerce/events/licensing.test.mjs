import assert from "node:assert/strict";
import fs from "node:fs";
import test from "node:test";

const readJson = (file) =>
  JSON.parse(fs.readFileSync(new URL(`../examples/v1/${file}`, import.meta.url), "utf8"));
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
const MAX_UINT32 = 4294967295;
test("license message generations are bounded and distinguish enable and disable", () => {
  assert.deepEqual(
    fs.readdirSync(new URL("v1/", import.meta.url)).sort(),
    ["license-desired.schema.json", "license-state.schema.json"],
    "event schema baseline files stay unchanged",
  );
  const licenseDesired = JSON.parse(
    fs.readFileSync(new URL("v1/license-desired.schema.json", import.meta.url)),
  );
  const licenseState = JSON.parse(
    fs.readFileSync(new URL("v1/license-state.schema.json", import.meta.url)),
  );
  // Event schema metadata and shared shape.
  for (const [name, schema] of [
    ["license-desired", licenseDesired],
    ["license-state", licenseState],
  ]) {
    assert.equal(schema.$schema, "https://json-schema.org/draft/2020-12/schema");
    assert.equal(
      schema.$id,
      `https://api.teck.cloud/contracts/commerce/v1/${name}-event.schema.json`,
    );
    for (const field of [
      "messageId",
      "occurredAt",
      "tenantId",
      "orderId",
      "subscriptionId",
      "revision",
    ])
      assert.ok(schema.required.includes(field), `${name} carries ${field}`);
    assert.equal(schema.properties.tenantId.format, "uuid");
    assert.equal(schema.properties.revision.maximum, MAX_UINT32);
    assert.equal(schema.additionalProperties, false);
    assert.equal(schema.oneOf.length, 2, `${name} distinguishes active/desired branches`);
  }
  assert.deepEqual(Object.keys(licenseDesired.properties).sort(), [
    "addOnCodes",
    "enabled",
    "messageId",
    "notAfter",
    "occurredAt",
    "orderId",
    "revision",
    "subscriptionId",
    "tenantId",
    "tier",
  ]);
  assert.deepEqual(Object.keys(licenseState.properties).sort(), [
    "desiredRevision",
    "expiresAt",
    "keyId",
    "licenseRevision",
    "messageId",
    "occurredAt",
    "orderId",
    "revision",
    "state",
    "subscriptionId",
    "tenantId",
  ]);
});

test("state echoes the desired generation and clears inactive license fields", () => {
  assert.ok(readJson("example-license-desired.json").event.revision >= 1);
  for (const file of ["example-license-state-active.json", "example-license-state-inactive.json"]) {
    const fixture = readJson(file);
    assert.equal(fixture.event.revision, fixture.event.desiredRevision, `${file} revision echo`);
    if (fixture.event.state === "active")
      for (const field of ["licenseRevision", "keyId", "expiresAt"])
        assert.notEqual(fixture.event[field], null, `${file} active ${field}`);
    else
      for (const field of ["licenseRevision", "keyId", "expiresAt"])
        assert.equal(fixture.event[field], null, `${file} inactive ${field}`);
  }
});

test("the license verification matrix covers all rejections", () => {
  const file = "example-license-verification.json";
  const fixture = readJson(file);
  const { valid, rejections } = fixture;
  assert.equal(valid.valid, true, `${file} valid result`);
  assert.equal(valid.rejection, null, `${file} valid rejection`);
  const expectedRejections = [
    "expired",
    "invalid_signature",
    "revoked",
    "unknown_key",
    "wrong_binding",
  ];
  for (const [index, item] of rejections.entries())
    assert.ok(
      expectedRejections.includes(item.rejection),
      `${file}.rejections[${index}].rejection has unsupported code ${item.rejection}`,
    );
  assert.deepEqual(rejections.map(({ rejection }) => rejection).sort(), expectedRejections);
  for (const rejection of rejections) {
    assert.equal(rejection.valid, false, `${file} rejection valid flag`);
    assert.equal(rejection.claims, null, `${file} rejection claims`);
  }
});

test("dedicated license claims bind to the exact order, desired event and outcome", () => {
  const desiredEvent = readJson("example-license-desired.json").event;
  const activeLicenseState = readJson("example-license-state-active.json").event;
  assert.equal(desiredEvent.enabled, true, "active outcome has enabled desired state");
  assert.match(desiredEvent.tenantId, UUID, "desired tenant is a UUID");
  assert.equal(
    desiredEvent.tenantId,
    activeLicenseState.tenantId,
    "desired outcome tenant binding",
  );
  assert.match(activeLicenseState.orderId, UUID, "outcome order is a UUID");
  assert.match(activeLicenseState.subscriptionId, UUID, "outcome subscription is a UUID");
  assert.equal(desiredEvent.orderId, activeLicenseState.orderId, "desired outcome order binding");
  assert.equal(
    desiredEvent.subscriptionId,
    activeLicenseState.subscriptionId,
    "desired outcome subscription binding",
  );
  assert.equal(desiredEvent.revision, activeLicenseState.revision, "desired outcome generation");
  assert.equal(
    activeLicenseState.desiredRevision,
    desiredEvent.revision,
    "desired outcome generation",
  );
  assert.ok(
    Date.parse(activeLicenseState.occurredAt) >= Date.parse(desiredEvent.occurredAt),
    "active outcome follows desired event",
  );
  assert.equal(activeLicenseState.expiresAt, desiredEvent.notAfter, "desired outcome expiry");

  const activeCustomer = readJson("example-order-dedicated-active.json").order;
  assert.equal(activeCustomer.orderId, desiredEvent.orderId);
  assert.equal(activeCustomer.subscriptionId, desiredEvent.subscriptionId);
  assert.equal(activeCustomer.updatedAt, activeLicenseState.occurredAt);
  assert.equal(activeCustomer.status, "active");
  assert.ok(activeCustomer?.license, "active outcome binds an exact-time licensed customer order");
  assert.equal(activeCustomer.tier, desiredEvent.tier, "desired customer tier binding");
  assert.deepEqual(
    activeCustomer.addOnCodes,
    desiredEvent.addOnCodes,
    "desired customer add-on binding",
  );
  assert.equal(activeLicenseState.licenseRevision, activeCustomer.license.revision);
  assert.equal(activeLicenseState.keyId, activeCustomer.license.keyId);
  assert.equal(activeLicenseState.expiresAt, activeCustomer.license.expiresAt);

  const licenseVerification = readJson("example-license-verification.json");
  const claims = licenseVerification.valid.claims;
  assert.equal(claims.tenantId, desiredEvent.tenantId, "license claims tenant binding");
  assert.equal(claims.orderId, desiredEvent.orderId, "license claims order binding");
  assert.equal(
    claims.subscriptionId,
    desiredEvent.subscriptionId,
    "license claims subscription binding",
  );
  assert.equal(claims.tier, desiredEvent.tier, "license claims desired tier binding");
  assert.deepEqual(
    claims.addOnCodes,
    desiredEvent.addOnCodes,
    "license claims desired add-on binding",
  );
  assert.equal(claims.keyId, activeLicenseState.keyId, "license claims key binding");
  assert.equal(
    claims.revision,
    activeLicenseState.licenseRevision,
    "license claims revision binding",
  );
  assert.equal(claims.expiresAt, activeLicenseState.expiresAt, "license claims expiry binding");
  assert.equal(claims.orderId, activeCustomer.orderId, "license claims customer order binding");
  assert.equal(
    claims.subscriptionId,
    activeCustomer.subscriptionId,
    "license claims customer subscription binding",
  );
});

test("shared license claims bind to verified scope and both current projections", () => {
  // Shared-tier verification binds the exact active customer/Admin snapshot and its envelope.
  const sharedLicenseVerification = readJson("example-license-verification-shared.json");
  const sharedClaims = sharedLicenseVerification.valid.claims;
  const sharedVerifiedContext = sharedLicenseVerification.verifiedContext;
  assert.ok(sharedVerifiedContext, "shared license verification declares its verified context");
  assert.match(sharedVerifiedContext.tenantId, UUID, "shared verified tenant context is a UUID");
  assert.equal(
    sharedClaims.tenantId,
    sharedVerifiedContext.tenantId,
    "shared license claims verified tenant context",
  );
  assert.equal(
    sharedClaims.subscriptionId,
    sharedVerifiedContext.subscriptionId,
    "shared license claims verified subscription context",
  );

  assert.equal(sharedLicenseVerification.valid.valid, true);
  assert.equal(sharedLicenseVerification.valid.rejection, null);
  const sharedActiveCustomer = readJson("example-order-shared-active.json").order;
  const sharedActiveAdmin = readJson("example-admin-order-shared-ready.json").order;
  assert.ok(
    sharedActiveCustomer?.license,
    "shared verification binds an active licensed customer order",
  );
  assert.ok(sharedActiveAdmin, "shared verification binds the active Admin order");
  assert.equal(
    sharedActiveCustomer.status,
    "active",
    "shared verification customer snapshot is active",
  );
  assert.equal(sharedActiveAdmin.status, "active", "shared verification Admin snapshot is active");
  assert.equal(
    sharedActiveAdmin.orderId,
    sharedActiveCustomer.orderId,
    "shared verification exact Admin order binding",
  );
  assert.equal(
    sharedActiveAdmin.subscriptionId,
    sharedActiveCustomer.subscriptionId,
    "shared verification exact Admin subscription binding",
  );
  assert.equal(
    sharedActiveAdmin.updatedAt,
    sharedActiveCustomer.updatedAt,
    "shared verification exact Admin snapshot time",
  );
  assert.equal(
    sharedActiveAdmin.revision,
    sharedActiveCustomer.revision,
    "shared verification exact Admin snapshot revision",
  );
  assert.equal(
    sharedActiveAdmin.status,
    sharedActiveCustomer.status,
    "shared verification exact Admin snapshot status",
  );
  assert.equal(
    sharedActiveAdmin.payment.status,
    "paid",
    "shared verification Admin payment is paid",
  );
  assert.ok(
    Date.parse(sharedActiveAdmin.payment.paidThrough) > Date.parse(sharedActiveAdmin.updatedAt),
    "shared verification current paid period",
  );
  assert.equal(
    sharedClaims.orderId,
    sharedActiveCustomer.orderId,
    "shared license claims order binding",
  );
  assert.equal(
    sharedClaims.subscriptionId,
    sharedActiveCustomer.subscriptionId,
    "shared license claims customer subscription binding",
  );
  assert.equal(sharedClaims.tier, sharedActiveCustomer.tier, "shared license claims tier binding");
  assert.equal(sharedClaims.tier, "shared", "shared license claims shared tier");
  assert.deepEqual(
    sharedClaims.addOnCodes,
    sharedActiveCustomer.addOnCodes,
    "shared license claims add-on binding",
  );
  assert.equal(
    sharedClaims.keyId,
    sharedActiveCustomer.license.keyId,
    "shared license claims key binding",
  );
  assert.equal(
    sharedClaims.revision,
    sharedActiveCustomer.license.revision,
    "shared license claims revision binding",
  );
  assert.equal(
    sharedClaims.expiresAt,
    sharedActiveCustomer.license.expiresAt,
    "shared license claims expiry binding",
  );
  assert.ok(
    Date.parse(sharedClaims.expiresAt) > Date.parse(sharedActiveCustomer.updatedAt),
    "shared license claims expiry is current",
  );
});

test("license fixtures retain an explicit event or verification role", () => {
  const expected = {
    "example-license-desired.json": "licenseDesiredEvent",
    "example-license-state-active.json": "licenseStateEvent",
    "example-license-state-inactive.json": "licenseStateEvent",
    "example-license-verification.json": "licenseVerification",
    "example-license-verification-shared.json": "licenseVerification",
  };
  const fixtures = fs
    .readdirSync(new URL("../examples/v1/", import.meta.url))
    .filter((file) => file.startsWith("example-license-") && file.endsWith(".json"));
  assert.deepEqual(new Set(fixtures), new Set(Object.keys(expected)));
  for (const file of fixtures) assert.equal(readJson(file).kind, expected[file], file);
});
