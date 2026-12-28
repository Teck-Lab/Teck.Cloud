import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";

const root =
  process.env.TECK_CONTRACT_ROOT ??
  path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../contracts/dedicated-postgresql");
const openApi = parse(fs.readFileSync(path.join(root, "http/v1", "openapi.yaml"), "utf8"));
const signalR = JSON.parse(
  fs.readFileSync(path.join(root, "events/v1", "signalr-events.schema.json"), "utf8"),
);
const realtimeSubscription = JSON.parse(
  fs.readFileSync(path.join(root, "events/v1", "realtime-subscription.schema.json"), "utf8"),
);

function schemaErrors(schema, value, path = "$", seen = new Set(), document = openApi) {
  if (schema.$ref) {
    assert.ok(!seen.has(schema.$ref), `cyclic schema reference ${schema.$ref}`);
    const next = new Set(seen).add(schema.$ref);
    const target = schema.$ref
      .split("/")
      .slice(1)
      .map((part) => part.replaceAll("~1", "/").replaceAll("~0", "~"))
      .reduce((current, key) => current?.[key], document);
    assert.ok(target, `unresolved schema reference ${schema.$ref}`);
    const { $ref, ...siblings } = schema;
    return [
      ...schemaErrors(target, value, path, next, document),
      ...schemaErrors(siblings, value, path, next, document),
    ];
  }

  const errors = [];
  if (schema.allOf)
    for (const member of schema.allOf)
      errors.push(...schemaErrors(member, value, path, seen, document));
  if (schema.oneOf) {
    const matches = schema.oneOf.filter(
      (member) => schemaErrors(member, value, path, seen, document).length === 0,
    );
    if (matches.length !== 1)
      errors.push(`${path} must match exactly one oneOf branch; matched ${matches.length}`);
  }
  if (schema.const !== undefined && value !== schema.const)
    errors.push(`${path} must equal ${JSON.stringify(schema.const)}`);
  if (schema.type) {
    const types = Array.isArray(schema.type) ? schema.type : [schema.type];
    const matches = types.some((type) =>
      type === "null"
        ? value === null
        : type === "object"
          ? value !== null && typeof value === "object" && !Array.isArray(value)
          : type === "array"
            ? Array.isArray(value)
            : type === "integer"
              ? Number.isInteger(value)
              : type === "number"
                ? typeof value === "number" && Number.isFinite(value)
                : typeof value === type,
    );
    if (!matches) return [`${path} must be ${types.join(" or ")}`];
  }
  if (
    schema.type === "object" &&
    value !== null &&
    typeof value === "object" &&
    !Array.isArray(value)
  ) {
    for (const required of schema.required ?? [])
      if (!(required in value)) errors.push(`${path}.${required} is required`);
    for (const [key, child] of Object.entries(schema.properties ?? {}))
      if (key in value)
        errors.push(...schemaErrors(child, value[key], `${path}.${key}`, seen, document));
    if (schema.additionalProperties === false)
      for (const key of Object.keys(value))
        if (!(key in (schema.properties ?? {}))) errors.push(`${path}.${key} is not allowed`);
  }
  if (schema.type === "array" && Array.isArray(value)) {
    if (schema.minItems !== undefined && value.length < schema.minItems)
      errors.push(`${path} must have at least ${schema.minItems} items`);
    if (schema.maxItems !== undefined && value.length > schema.maxItems)
      errors.push(`${path} must have at most ${schema.maxItems} items`);
    for (const [index, item] of value.entries()) {
      const child = schema.prefixItems?.[index] ?? schema.items;
      if (child === false) errors.push(`${path}[${index}] is not allowed`);
      else if (child && child !== true)
        errors.push(...schemaErrors(child, item, `${path}[${index}]`, seen, document));
    }
  }
  if (schema.enum && !schema.enum.includes(value))
    errors.push(
      `${path} must be one of ${schema.enum.map((entry) => JSON.stringify(entry)).join(", ")}`,
    );
  if (typeof value === "string") {
    if (schema.pattern && !new RegExp(schema.pattern).test(value))
      errors.push(`${path} does not match ${schema.pattern}`);
    if (schema.minLength !== undefined && value.length < schema.minLength)
      errors.push(`${path} is shorter than ${schema.minLength}`);
    if (schema.maxLength !== undefined && value.length > schema.maxLength)
      errors.push(`${path} is longer than ${schema.maxLength}`);
    if (
      schema.format === "date-time" &&
      (!value.endsWith("Z") || !Number.isFinite(Date.parse(value)))
    )
      errors.push(`${path} must be an RFC 3339 UTC timestamp ending in Z`);
  }
  if (typeof value === "number") {
    if (schema.minimum !== undefined && value < schema.minimum)
      errors.push(`${path} is below ${schema.minimum}`);
    if (schema.maximum !== undefined && value > schema.maximum)
      errors.push(`${path} is above ${schema.maximum}`);
  }
  return errors;
}
function signalRErrors(value) {
  const errors = [];
  errors.push(
    ...schemaErrors(signalR.$defs.operationChangedInvocation, value, "$", new Set(), signalR),
  );
  for (const argument of value.arguments ?? [])
    errors.push(
      ...schemaErrors(signalR.$defs.operationChangedHint, argument, "$", new Set(), signalR),
    );
  return errors;
}

function assertMatches(schema, value, label) {
  const errors = schemaErrors(schema, value);
  assert.deepEqual(errors, [], `${label}: ${errors.join("; ")}`);
}

assert.equal(openApi.openapi, "3.1.0", "OpenAPI must use 3.1.0");
assert.equal(openApi.info.version, "1.0.0", "contract must be versioned 1.0.0");
assert.ok(Object.keys(openApi.paths).length > 0, "OpenAPI must define routes");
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

const operations = Object.values(openApi.paths).flatMap((pathItem) =>
  Object.values(pathItem).filter(
    (operation) => operation && typeof operation === "object" && operation.operationId,
  ),
);
const operationIds = operations.map((operation) => operation.operationId);
assert.equal(new Set(operationIds).size, operationIds.length, "operationId values must be unique");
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
assert.deepEqual(
  schemaErrors(
    { $ref: "#/components/schemas/CreateOrderRequest" },
    { offeringId: "off_demo", optionId: "opt_demo", tenantId: "ten_other" },
  ).length > 0,
  true,
  "customer requests must reject tenant scope input",
);

const catalogExamples = [
  ["example-offerings-dedicated-database.json", "dedicatedDatabase"],
  ["example-offerings-dedicated-cluster.json", "dedicatedCluster"],
];
const catalogItems = [];
for (const [fileName, expectedKind] of catalogExamples) {
  const catalog = JSON.parse(fs.readFileSync(path.join(root, "examples/v1", fileName), "utf8"));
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
assert.ok(
  openApi.paths["/v1/dedicated-database/offerings"]?.get,
  "authoritative offerings route is required",
);
const exampleFiles = fs
  .readdirSync(path.join(root, "examples/v1"))
  .filter((name) => name.endsWith(".json") && name.startsWith("example-"));
const requiredFixtures = [
  "example-payment-pending.json",
  "example-migration-progress.json",
  "example-operation-complete.json",
  "example-stale-overlapping-notifications.json",
  "example-manual-exception.json",
  "example-problems.json",
  "example-offerings-dedicated-database.json",
  "example-offerings-dedicated-cluster.json",
];
for (const name of requiredFixtures)
  assert.ok(exampleFiles.includes(name), `missing required example fixture ${name}`);
const snapshots = {
  MigrationProgress: "example-migration-progress.json",
  OperationComplete: "example-operation-complete.json",
};
for (const [name, example] of Object.entries(openApi.components.examples)) {
  const schemaName = Object.hasOwn(snapshots, name)
    ? "OperationSnapshot"
    : name === "PaymentPendingOrder"
      ? "CustomerOrder"
      : "Problem";
  assertMatches(
    { $ref: `#/components/schemas/${schemaName}` },
    example.value,
    `OpenAPI example ${name}`,
  );
}

for (const file of exampleFiles) {
  const example = JSON.parse(fs.readFileSync(path.join(root, "examples/v1", file), "utf8"));
  if (example.kind === "paymentPendingOrder") {
    assertMatches({ $ref: "#/components/schemas/CustomerOrder" }, example.order, file);
    assert.equal(example.order.status, "paymentPending");
    assert.equal(example.order.paymentStatus, "pending");
  } else if (example.kind === "operationSnapshot" || example.kind === "adminOperationSnapshot") {
    const snapshotSchema =
      example.kind === "adminOperationSnapshot" ? "AdminOperationSnapshot" : "OperationSnapshot";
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
  } else if (example.kind === "notificationRace") {
    assert.deepEqual(signalRErrors(example.stale), [], `${file} stale hint must match schema`);
    assert.deepEqual(
      signalRErrors(example.overlapping),
      [],
      `${file} overlapping hint must match schema`,
    );
    assert.ok(
      BigInt(example.stale.arguments[0].revision) <
        BigInt(example.overlapping.arguments[0].revision),
      `${file} compares revisions numerically`,
    );
    assert.ok(example.orderId, `${file} has an order subscription scope`);
    assert.deepEqual(
      schemaErrors(
        realtimeSubscription.$defs.subscribeToOrder,
        example.reconnect.subscribe,
        "$",
        new Set(),
        realtimeSubscription,
      ),
      [],
      `${file} reconnect subscription must match the client-to-server schema`,
    );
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
    assert.deepEqual(
      schemaErrors(
        signalR.$defs.completionMessage,
        example.reconnect.completion,
        "$",
        new Set(),
        signalR,
      ),
      [],
      `${file} resubscription completion must match the server-to-client schema`,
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
      const matchingBranches = signalR.$defs.completionMessage.oneOf.filter(
        (branch) => schemaErrors(branch, completion, "$", new Set(), signalR).length === 0,
      );
      assert.equal(
        matchingBranches.length,
        1,
        `${file} ${failure} completion must match one server-to-client schema branch`,
      );
      assert.deepEqual(
        schemaErrors(signalR.$defs.completionMessage, completion, "$", new Set(), signalR),
        [],
        `${file} ${failure} completion must match the server-to-client schema`,
      );
    }
    assert.ok(example.reconnectRule.includes("do not fetch a snapshot"));
    assert.ok(example.reconnectRule.includes("bounded exponential backoff"));
    for (const invalidCompletion of [
      { ...example.reconnect.completion, result: null },
      { ...example.reconnect.completion, error: "INTERNAL_ERROR" },
    ]) {
      const matchingBranches = signalR.$defs.completionMessage.oneOf.filter(
        (branch) => schemaErrors(branch, invalidCompletion, "$", new Set(), signalR).length === 0,
      );
      assert.equal(
        matchingBranches.length,
        0,
        `${file} invalid completion must be void without result or a declared error`,
      );
    }
    assert.ok(
      example.reconnectRule.indexOf("resubscribe") < example.reconnectRule.indexOf("fetch"),
    );
    assert.ok(example.reconnectRule.includes("await"));
  } else if (example.kind === "problemCatalog") {
    for (const problem of example.examples)
      assertMatches({ $ref: "#/components/schemas/Problem" }, problem, `${file} problem`);
  } else if (
    file === "example-offerings-dedicated-database.json" ||
    file === "example-offerings-dedicated-cluster.json"
  ) {
    assert.ok(example.items.length === 1, `${file} has exactly one catalog item`);
  } else {
    assert.fail(`${file} has unknown fixture kind ${example.kind}`);
  }
}

const pending = JSON.parse(
  fs.readFileSync(path.join(root, "examples/v1", "example-payment-pending.json"), "utf8"),
);
assert.match(pending.order.priceSnapshot.capturedAt, /Z$/, "payment price snapshot uses UTC");
const progress = JSON.parse(
  fs.readFileSync(path.join(root, "examples/v1", "example-migration-progress.json"), "utf8"),
);
assert.equal(progress.snapshot.requiredStepCount, 10);
assert.equal(progress.snapshot.succeededStepCount, 3);
assert.equal(progress.snapshot.failedStepCount, 1);
const manualException = JSON.parse(
  fs.readFileSync(path.join(root, "examples/v1", "example-manual-exception.json"), "utf8"),
);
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
const problemFixture = JSON.parse(
  fs.readFileSync(path.join(root, "examples/v1", "example-problems.json"), "utf8"),
);
for (const problem of problemFixture.examples)
  assertMatches({ $ref: "#/components/schemas/Problem" }, problem, "problem fixture");
const signalRFixture = JSON.parse(
  fs.readFileSync(
    path.join(root, "examples/v1", "example-stale-overlapping-notifications.json"),
    "utf8",
  ),
);
for (const hint of [signalRFixture.stale, signalRFixture.overlapping])
  assert.deepEqual(
    schemaErrors(signalR.$defs.operationChangedInvocation, hint, "$", new Set(), signalR),
    [],
    "SignalR invocation must match the declared schema",
  );
for (const hint of [signalRFixture.stale, signalRFixture.overlapping])
  assert.deepEqual(
    schemaErrors(signalR.$defs.operationChangedHint, hint.arguments[0], "$", new Set(), signalR),
    [],
    "SignalR hint arguments must match the declared schema",
  );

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
for (const invocation of clientInvocations)
  assert.deepEqual(
    schemaErrors(realtimeSubscription, invocation, "$", new Set(), realtimeSubscription),
    [],
    `Client invocation ${invocation.target} must match the realtime subscription schema`,
  );

for (const [name, file] of Object.entries(snapshots)) {
  const { snapshot } = JSON.parse(fs.readFileSync(path.join(root, "examples/v1", file), "utf8"));
  assert.deepEqual(
    openApi.components.examples[name]?.value,
    snapshot,
    `${name} must match ${file}`,
  );
}

console.log(
  `Validated ${Object.keys(openApi.paths).length} paths, ${operations.length} operations, ${exampleFiles.length} fixtures, SignalR event schema and v1 additive compatibility.`,
);
