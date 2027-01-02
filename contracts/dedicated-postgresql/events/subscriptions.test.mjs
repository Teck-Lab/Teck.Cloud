import assert from "node:assert/strict";
import fs from "node:fs";
import test from "node:test";

const readJson = (file) =>
  JSON.parse(fs.readFileSync(new URL(`../examples/v1/${file}`, import.meta.url), "utf8"));

import Ajv2020 from "ajv/dist/2020.js";
import addFormats from "ajv-formats";

const signalR = JSON.parse(
  fs.readFileSync(new URL("v1/signalr-events.schema.json", import.meta.url)),
);
const realtimeSubscription = JSON.parse(
  fs.readFileSync(new URL("v1/realtime-subscription.schema.json", import.meta.url)),
);
const ajv = addFormats(new Ajv2020({ ownProperties: true }));
const validSubscription = ajv.compile(realtimeSubscription);
ajv.addSchema(signalR);
const validCompletion = ajv.getSchema(`${signalR.$id}#/$defs/completionMessage`);
test("SignalR distinguishes terminal visibility failures and retryable outages", () => {
  for (const schema of [signalR, realtimeSubscription]) {
    assert.equal(schema.$schema, "https://json-schema.org/draft/2020-12/schema");
    assert.match(
      schema.$id,
      /^https:\/\/api\.teck\.cloud\/contracts\/dedicated-postgresql\/v1\/.+\.schema\.json$/,
    );
  }
  assert.equal(
    signalR.$id,
    "https://api.teck.cloud/contracts/dedicated-postgresql/v1/signalr-events.schema.json",
  );
  assert.equal(
    realtimeSubscription.$id,
    "https://api.teck.cloud/contracts/dedicated-postgresql/v1/realtime-subscription.schema.json",
  );
  assert.ok(
    signalR.description.includes("RESOURCE_NOT_VISIBLE is terminal") &&
      signalR.description.includes("do not retry or fetch") &&
      signalR.description.includes("SERVICE_UNAVAILABLE is transient") &&
      signalR.description.includes("bounded exponential backoff and jitter") &&
      signalR.description.includes("Unknown error codes are non-retryable") &&
      signalR.description.includes("successful void SubscribeToOrder Completion permits"),
    "SignalR schema must normatively define subscription failure and snapshot recovery",
  );
  const [completionSuccessSchema, completionErrorSchema] = signalR.$defs.completionMessage.oneOf;
  assert.ok(
    completionSuccessSchema.description.includes("Successful void") &&
      completionSuccessSchema.description.includes("no result or error") &&
      completionSuccessSchema.description.includes("may fetch the authenticated snapshot"),
    "SignalR success branch must normatively permit snapshot fetch only after successful completion",
  );
  assert.ok(
    completionErrorSchema.description.includes("RESOURCE_NOT_VISIBLE is terminal") &&
      completionErrorSchema.description.includes("no retry or fetch") &&
      completionErrorSchema.description.includes("SERVICE_UNAVAILABLE is transient") &&
      completionErrorSchema.description.includes("bounded jittered exponential backoff") &&
      completionErrorSchema.description.includes("Unknown codes stop watching") &&
      completionErrorSchema.description.includes("no result"),
    "SignalR error branch must normatively define terminal and transient recovery",
  );
  assert.deepEqual(
    realtimeSubscription.oneOf.map((branch) => branch.$ref),
    ["#/$defs/subscribeToOrder", "#/$defs/unsubscribeFromOrder"],
  );
  for (const [name, schema] of Object.entries(realtimeSubscription.$defs)) {
    assert.deepEqual(schema.required, ["type", "invocationId", "target", "arguments"]);
    assert.equal(schema.properties.arguments.minItems, 1);
    assert.equal(schema.properties.arguments.maxItems, 1);
    assert.equal(schema.properties.arguments.items, false);
    const selection = schema.properties.arguments.prefixItems[0];
    assert.deepEqual(selection.required, ["orderId"]);
    assert.equal(selection.properties.orderId.pattern, "^ord_[A-Za-z0-9_-]+$");
    assert.equal(selection.additionalProperties, false);
    assert.equal(selection.properties.tenantId, undefined, `${name} cannot supply tenantId`);
    assert.equal(selection.properties.groupName, undefined, `${name} cannot supply groupName`);
    assert.match(name, /^(subscribeToOrder|unsubscribeFromOrder)$/);
  }
});

test("only order IDs can be subscription arguments", () => {
  const clientInvocations = [
    {
      type: 1,
      invocationId: "1",
      target: "SubscribeToOrder",
      arguments: [{ orderId: "ord_migration_demo" }],
    },
    {
      type: 1,
      invocationId: "2",
      target: "UnsubscribeFromOrder",
      arguments: [{ orderId: "ord_migration_demo" }],
    },
  ];

  for (const invocation of clientInvocations) {
    assert.ok(validSubscription(invocation), ajv.errorsText(validSubscription.errors));
    for (const field of ["tenantId", "groupName"]) {
      assert.equal(
        validSubscription({
          ...invocation,
          arguments: [{ ...invocation.arguments[0], [field]: "other" }],
        }),
        false,
      );
    }
  }
});

test("snapshot recovery waits for the matching successful void completion", () => {
  const file = "example-stale-overlapping-notifications.json";
  const example = readJson(file);
  assert.equal(example.reconnect.subscribe.target, "SubscribeToOrder");
  assert.ok(
    BigInt(example.stale.arguments[0].revision) < BigInt(example.overlapping.arguments[0].revision),
    `${file} compares revisions numerically`,
  );
  assert.ok(example.orderId, `${file} has an order subscription scope`);
  assert.equal(example.reconnect.subscribe.arguments[0].orderId, example.orderId);
  assert.equal(example.reconnect.completion.type, 3);
  assert.equal(
    example.reconnect.completion.invocationId,
    example.reconnect.subscribe.invocationId,
    `${file} reconnect.completion.invocationId must match reconnect.subscribe.invocationId`,
  );
  assert.equal("result" in example.reconnect.completion, false);
  assert.equal("error" in example.reconnect.completion, false);
  assert.equal(
    example.reconnect.snapshotRequest,
    "GET /v1/dedicated-database/operations/op_migration_demo",
  );
  for (const [failure, expectedError] of Object.entries({
    notVisible: "RESOURCE_NOT_VISIBLE",
    unavailable: "SERVICE_UNAVAILABLE",
  })) {
    const completion = example.subscriptionFailureExamples[failure];
    assert.equal(
      completion.invocationId,
      failure === "notVisible" ? "28" : "29",
      `${file} ${failure} completion keeps its invocation correlation`,
    );
    assert.equal(completion.error, expectedError);
    assert.ok(
      ["RESOURCE_NOT_VISIBLE", "SERVICE_UNAVAILABLE"].includes(completion.error),
      `${file} ${failure} completion error must be a declared subscription code`,
    );
    assert.equal(
      "result" in completion,
      false,
      `${file} ${failure} completion must not include a result`,
    );

    assert.ok(validCompletion(completion), ajv.errorsText(validCompletion.errors));
    assert.equal(validCompletion({ ...completion, result: null }), false);
  }
  assert.ok(example.reconnectRule.includes("do not fetch a snapshot"));
  assert.ok(example.reconnectRule.includes("bounded exponential backoff"));
  for (const invalidCompletion of [
    { ...example.reconnect.completion, result: null },
    { ...example.reconnect.completion, error: "INTERNAL_ERROR" },
  ]) {
    assert.equal(validCompletion(invalidCompletion), false);
  }
  assert.ok(example.reconnectRule.indexOf("resubscribe") < example.reconnectRule.indexOf("fetch"));
  assert.ok(example.reconnectRule.includes("await"));
});
