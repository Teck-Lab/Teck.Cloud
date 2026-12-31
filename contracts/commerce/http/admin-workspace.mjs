// Live Commerce Admin v1 workspace contract validator.
//
// Ported from the stage-1 candidate assertions so the accepted Admin workspace
// contract, its synthetic examples and its live OpenAPI boundary keep their
// transport assertions. Importing this module reads no file until
// verifyCommerceAdminWorkspace runs.

import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { parse } from "yaml";

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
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

const FROZEN_PUBLIC_SERVERS = [{ url: "https://api.teck.cloud" }];

function pointerValue(document, pointer) {
  const parts = pointer
    .split("/")
    .slice(1)
    .map((part) => part.replaceAll("~1", "/").replaceAll("~0", "~"));
  let current = document;
  for (const part of parts) {
    if (current === null || typeof current !== "object" || !Object.hasOwn(current, part))
      return undefined;
    current = current[part];
  }
  return current;
}

function collectDocumentAnchors(document) {
  const anchors = new Set();
  const visit = (node) => {
    if (!node || typeof node !== "object") return;
    if (Array.isArray(node)) {
      for (const child of node) visit(child);
      return;
    }
    for (const key of ["$anchor", "$dynamicAnchor"])
      if (typeof node[key] === "string") anchors.add(node[key]);
    for (const child of Object.values(node)) visit(child);
  };
  visit(document);
  return anchors;
}

// OpenAPI 3.1 schema references must resolve inside the validated document,
// including dynamic references and anchors. A base-URI change ($id) would
// retarget resolution outside this boundary, so it fails closed too.
function assertLocalReferenceBoundary(document, label) {
  const anchors = collectDocumentAnchors(document);
  const assertReference = (reference, pointer) => {
    assert.equal(
      typeof reference,
      "string",
      `${label} ${pointer} must be a string reference; found ${JSON.stringify(reference)}`,
    );
    assert.match(
      reference,
      /^#/u,
      `${label} ${pointer} reference ${JSON.stringify(reference)} must resolve inside the validated document; external files, URLs and base-URI changes are outside the validated boundary`,
    );
    if (reference === "#") return;
    if (reference.startsWith("#/")) {
      assert.notEqual(
        pointerValue(document, reference),
        undefined,
        `${label} ${pointer} reference ${reference} does not resolve inside the validated document`,
      );
      return;
    }
    const anchor = reference.slice(1);
    assert.ok(
      anchors.has(anchor),
      `${label} ${pointer} reference ${JSON.stringify(reference)} has no $anchor or $dynamicAnchor named ${anchor} inside the validated document`,
    );
  };
  const visit = (node, pointer) => {
    if (!node || typeof node !== "object") return;
    if (Array.isArray(node)) {
      for (const [index, child] of node.entries()) visit(child, `${pointer}/${index}`);
      return;
    }
    for (const [key, value] of Object.entries(node)) {
      const childPointer = `${pointer}/${key}`;
      if (key === "$id")
        assert.fail(
          `${label} ${childPointer} declares $id, which changes the base URI; every OpenAPI 3.1 schema reference must resolve inside the validated document instead of being retargeted outside it`,
        );
      if (key === "$ref" || key === "$dynamicRef") assertReference(value, childPointer);
      visit(value, childPointer);
    }
  };
  visit(document, "$");
}

function resolveResponseObject(document, response, label) {
  let current = response;
  const seen = new Set();
  while (
    current &&
    typeof current === "object" &&
    !Array.isArray(current) &&
    current.$ref !== undefined
  ) {
    const reference = current.$ref;
    assert.equal(
      typeof reference,
      "string",
      `${label} response $ref must be a string; found ${JSON.stringify(reference)}`,
    );
    assert.match(
      reference,
      /^#\//u,
      `${label} response $ref ${JSON.stringify(reference)} must resolve inside the validated document; external files, URLs and base-URI changes are outside the validated boundary`,
    );
    assert.ok(!seen.has(reference), `${label} response $ref ${reference} is cyclic`);
    seen.add(reference);
    const target = pointerValue(document, reference);
    assert.ok(
      target && typeof target === "object" && !Array.isArray(target),
      `${label} response $ref ${reference} does not resolve inside the validated document`,
    );
    current = target;
  }
  assert.ok(
    current && typeof current === "object" && !Array.isArray(current),
    `${label} must be a Response Object; found ${JSON.stringify(current)}`,
  );
  return current;
}

// Validate a success body against the schema actually mounted at the frozen
// success response, not just the component example's semantic mapping. A
// missing response, a response without the frozen media type, or a non-object
// schema fails under the supplied label before any body is materialized.

function assertCommerceSuccessBody(document, operation, status, mediaType, body, label) {
  const response = resolveResponseObject(document, operation.responses?.[String(status)], label);
  const schema = response.content?.[mediaType]?.schema;
  assert.ok(
    schema && typeof schema === "object" && !Array.isArray(schema),
    `${label} is missing or invalid`,
  );
  assertMatches(document, schema, body, label);
}

function resolveExampleValue(document, example, label) {
  let current = example;
  const seen = new Set();
  while (
    current &&
    typeof current === "object" &&
    !Array.isArray(current) &&
    current.$ref !== undefined
  ) {
    const reference = current.$ref;
    assert.equal(
      typeof reference,
      "string",
      `${label} example $ref must be a string; found ${JSON.stringify(reference)}`,
    );
    assert.match(
      reference,
      /^#\//u,
      `${label} example $ref ${JSON.stringify(reference)} must resolve inside the validated document; external files, URLs and base-URI changes are outside the validated boundary`,
    );
    assert.ok(!seen.has(reference), `${label} example $ref ${reference} is cyclic`);
    seen.add(reference);
    current = pointerValue(document, reference);
    assert.ok(
      current && typeof current === "object" && !Array.isArray(current),
      `${label} example $ref ${reference} does not resolve inside the validated document`,
    );
  }
  assert.ok(
    current && typeof current === "object" && !Array.isArray(current),
    `${label} must be an Example Object; found ${JSON.stringify(current)}`,
  );
  assert.equal(
    Object.hasOwn(current, "externalValue"),
    false,
    `${label} must not use externalValue; examples must be inline in the validated document`,
  );
  assert.ok(Object.hasOwn(current, "value"), `${label} must mount an inline example value`);
  return current.value;
}

function assertNoWebhooks(document, label) {
  assert.equal(
    Object.hasOwn(document, "webhooks"),
    false,
    `${label} OpenAPI must not declare webhooks; the frozen public v1 wire has exactly ten path operations and no webhook operations; found ${JSON.stringify(Object.keys(document.webhooks ?? {}))}`,
  );
  assert.equal(
    Object.hasOwn(document.components ?? {}, "callbacks"),
    false,
    `${label} OpenAPI components must not declare callbacks; the frozen public v1 wire has no callback operations; found ${JSON.stringify(Object.keys(document.components?.callbacks ?? {}))}`,
  );
}

function assertNoOperationCallbacks(operationLabel, operation) {
  assert.equal(
    Object.hasOwn(operation, "callbacks"),
    false,
    `${operationLabel} must not declare callbacks; the frozen public v1 wire has no callback operations; found ${JSON.stringify(Object.keys(operation.callbacks ?? {}))}`,
  );
}

function schemaErrors(schema, value, pointer = "$", seen = new Set(), document) {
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
      ...schemaErrors(target, value, pointer, next, document),
      ...schemaErrors(siblings, value, pointer, next, document),
    ];
  }

  const errors = [];
  if (schema.allOf)
    for (const member of schema.allOf)
      errors.push(...schemaErrors(member, value, pointer, seen, document));
  if (schema.oneOf) {
    const matches = schema.oneOf.filter(
      (member) => schemaErrors(member, value, pointer, seen, document).length === 0,
    );
    if (matches.length !== 1)
      errors.push(`${pointer} must match exactly one oneOf branch; matched ${matches.length}`);
  }
  if (schema.const !== undefined && value !== schema.const)
    errors.push(`${pointer} must equal ${JSON.stringify(schema.const)}`);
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
    if (!matches) return [`${pointer} must be ${types.join(" or ")}`];
  }
  if (
    schema.type === "object" &&
    value !== null &&
    typeof value === "object" &&
    !Array.isArray(value)
  ) {
    for (const required of schema.required ?? [])
      if (!Object.hasOwn(value, required)) errors.push(`${pointer}.${required} is required`);
    for (const [key, child] of Object.entries(schema.properties ?? {}))
      if (Object.hasOwn(value, key))
        errors.push(...schemaErrors(child, value[key], `${pointer}.${key}`, seen, document));
    if (schema.additionalProperties === false)
      for (const key of Object.keys(value))
        if (!Object.hasOwn(schema.properties ?? {}, key))
          errors.push(`${pointer}.${key} is not allowed`);
  }
  if (schema.type === "array" && Array.isArray(value)) {
    if (schema.minItems !== undefined && value.length < schema.minItems)
      errors.push(`${pointer} must have at least ${schema.minItems} items`);
    if (schema.maxItems !== undefined && value.length > schema.maxItems)
      errors.push(`${pointer} must have at most ${schema.maxItems} items`);
    if (schema.uniqueItems) {
      const serialized = value.map((entry) => JSON.stringify(entry));
      if (new Set(serialized).size !== serialized.length)
        errors.push(`${pointer} must not contain duplicate items`);
    }
    for (const [index, item] of value.entries()) {
      const child = schema.prefixItems?.[index] ?? schema.items;
      if (child === false) errors.push(`${pointer}[${index}] is not allowed`);
      else if (child && child !== true)
        errors.push(...schemaErrors(child, item, `${pointer}[${index}]`, seen, document));
    }
  }
  if (schema.enum && !schema.enum.includes(value))
    errors.push(
      `${pointer} must be one of ${schema.enum.map((entry) => JSON.stringify(entry)).join(", ")}`,
    );
  if (typeof value === "string") {
    if (schema.pattern && !new RegExp(schema.pattern, "u").test(value))
      errors.push(`${pointer} does not match ${schema.pattern}`);
    if (schema.format === "uuid" && !UUID.test(value))
      errors.push(`${pointer} must be a lowercase UUID`);
    if (schema.minLength !== undefined && value.length < schema.minLength)
      errors.push(`${pointer} is shorter than ${schema.minLength}`);
    if (schema.maxLength !== undefined && value.length > schema.maxLength)
      errors.push(`${pointer} is longer than ${schema.maxLength}`);
    if (
      schema.format === "date-time" &&
      (!value.endsWith("Z") || !Number.isFinite(Date.parse(value)))
    )
      errors.push(`${pointer} must be an RFC 3339 UTC timestamp ending in Z`);
  }
  if (typeof value === "number") {
    if (schema.minimum !== undefined && value < schema.minimum)
      errors.push(`${pointer} is below ${schema.minimum}`);
    if (schema.maximum !== undefined && value > schema.maximum)
      errors.push(`${pointer} is above ${schema.maximum}`);
  }
  return errors;
}

function assertMatches(document, schema, value, label) {
  const errors = schemaErrors(schema, value, "$", new Set(), document);
  assert.deepEqual(errors, [], `${label}: ${errors.join("; ")}`);
}

const HTTP_METHODS = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];

function operationsOf(document, label = "OpenAPI") {
  const operations = [];
  for (const [route, pathItem] of Object.entries(document.paths ?? {})) {
    if (!pathItem || typeof pathItem !== "object" || Array.isArray(pathItem)) continue;
    assert.equal(
      Object.hasOwn(pathItem, "$ref"),
      false,
      `${label} path ${route} must be an inline Path Item; Path Item references are not allowed in the frozen public documents because a referenced path could bypass the route, bearer and effective-origin checks`,
    );
    for (const method of HTTP_METHODS) {
      const operation = pathItem[method];
      if (!operation || typeof operation !== "object" || Array.isArray(operation)) continue;
      assert.ok(
        typeof operation.operationId === "string" && operation.operationId.trim().length > 0,
        `${label} operation ${method.toUpperCase()} ${route} must declare an operationId`,
      );
      operations.push({ method, route, operation });
    }
  }
  return operations;
}

function assertBearerAuthScheme(document, label) {
  const bearerAuth = document.components?.securitySchemes?.bearerAuth;
  assert.ok(
    bearerAuth && typeof bearerAuth === "object" && !Array.isArray(bearerAuth),
    `${label} must declare components.securitySchemes.bearerAuth as an HTTP bearer scheme`,
  );
  const expected = { type: "http", scheme: "bearer", bearerFormat: "JWT" };
  const { description, ...declared } = bearerAuth;
  assert.deepEqual(
    declared,
    expected,
    `${label} components.securitySchemes.bearerAuth must declare exactly the HTTP bearer semantics ${JSON.stringify(expected)} and may add only a description string; found ${JSON.stringify(bearerAuth)}`,
  );
  if (Object.hasOwn(bearerAuth, "description"))
    assert.equal(
      typeof description,
      "string",
      `${label} components.securitySchemes.bearerAuth description must be a string`,
    );
}

// Public clients only ever call the frozen edge origin. OpenAPI lets a path or
// an operation override the document servers, so the verifier walks every
// declaration and every operation's effective servers instead of trusting the
// document-level first entry.
function assertFrozenEdgeOrigin(document, label) {
  const frozen = JSON.stringify(FROZEN_PUBLIC_SERVERS);
  assert.deepEqual(
    document.servers,
    FROZEN_PUBLIC_SERVERS,
    `${label} document-level servers must be exactly ${frozen}: one frozen HTTPS origin with no variables and no second entry; found ${JSON.stringify(document.servers)}`,
  );
  for (const [route, pathItem] of Object.entries(document.paths ?? {})) {
    if (!pathItem || typeof pathItem !== "object" || Array.isArray(pathItem)) continue;
    const operations = HTTP_METHODS.map((method) => [method, pathItem[method]]).filter(
      ([, operation]) => operation && typeof operation === "object" && !Array.isArray(operation),
    );
    for (const [method, operation] of operations) {
      const operationLabel = `${label} operation ${operation.operationId} (${method.toUpperCase()} ${route})`;
      const effective = operation.servers ?? pathItem.servers ?? document.servers;
      assert.deepEqual(
        effective,
        FROZEN_PUBLIC_SERVERS,
        `${operationLabel} effective servers must be exactly ${frozen}: a single entry, the exact HTTPS URL, no variables, no second server and no path- or operation-level override; document ${JSON.stringify(document.servers)}, path ${JSON.stringify(pathItem.servers)} and operation ${JSON.stringify(operation.servers)} resolve to ${JSON.stringify(effective)}`,
      );
      assert.equal(
        Object.hasOwn(operation, "servers"),
        false,
        `${operationLabel} must not declare an operation-level server override; the frozen origin ${frozen} is inherited from the path or document; found operation servers ${JSON.stringify(operation.servers)}`,
      );
    }
    if (Object.hasOwn(pathItem, "servers")) {
      const operationIds =
        operations.map(([, { operationId }]) => operationId).join(", ") || "(none declared)";
      assert.deepEqual(
        pathItem.servers,
        FROZEN_PUBLIC_SERVERS,
        `${label} path ${route} must not declare a path-level server override for operation(s) ${operationIds}; the frozen origin ${frozen} is inherited from the document; found path servers ${JSON.stringify(pathItem.servers)}`,
      );
      // The equality check above keeps the effective-origin diagnostic for a
      // non-frozen override; a value equal to the frozen origin used to pass
      // here, so every path-level servers key is structurally rejected.
      assert.fail(
        `${label} path ${route} must not declare path-level servers for operation(s) ${operationIds}: path-level server declarations are frozen out regardless of value, so every operation inherits the document-level frozen origin ${frozen}; found path servers ${JSON.stringify(pathItem.servers)}`,
      );
    }
  }
}

function collectPropertyNames(schemas) {
  const names = new Set();
  const visit = (node) => {
    if (!node || typeof node !== "object") return;
    if (Array.isArray(node)) {
      for (const entry of node) visit(entry);
      return;
    }
    if (node.properties && typeof node.properties === "object")
      for (const key of Object.keys(node.properties)) {
        names.add(key);
        visit(node.properties[key]);
      }
    for (const key of ["items", "oneOf", "allOf", "anyOf", "additionalProperties", "prefixItems"])
      visit(node[key]);
  };
  visit(schemas);
  return names;
}

function parseTopologyJson(text) {
  const json = JSON.parse(text);
  parse(text, { uniqueKeys: true });
  return json;
}

export const ADMIN_OPENAPI_FILE = "admin.openapi.yaml";
const CANDIDATE_ADMIN_WORKSPACE_OPERATIONS = [
  {
    method: "get",
    path: "/v1/admin/commerce/organizations",
    operationId: "searchAdminCommerceOrganizations",
    successSchema: "OrganizationPage",
    successExamples: { mixedCase: "OrganizationSearchMixedCase" },
    responses: ["200", "400", "401", "403", "503"],
    errorCodes: {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      503: ["dependency_unavailable"],
    },
    parameters: ["OrganizationName", "Limit", "Cursor"],
  },
  {
    method: "get",
    path: "/v1/admin/commerce/order-lookup/{orderId}",
    operationId: "resolveAdminCommerceOrder",
    successSchema: "Organization",
    successExamples: { found: "OrderLookupOrganization" },
    responses: ["200", "400", "401", "403", "404", "503"],
    errorCodes: {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      404: ["not_found"],
      503: ["dependency_unavailable"],
    },
    parameters: ["OrderId"],
  },
  {
    method: "get",
    path: "/v1/admin/commerce/tenants/{tenantId}/workspace",
    operationId: "getAdminCommerceWorkspace",
    successSchema: "Workspace",
    successExamples: { empty: "AdminWorkspaceEmpty", recent: "AdminWorkspaceRecent" },
    responses: ["200", "400", "401", "403", "503"],
    errorCodes: {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      503: ["dependency_unavailable"],
    },
    parameters: ["TenantId"],
  },
  {
    method: "get",
    path: "/v1/admin/commerce/order-work-queue",
    operationId: "listAdminCommerceOrderWorkQueue",
    successSchema: "QueuePage",
    successExamples: {
      continuationFirst: "AdminWorkQueueFirstPage",
      continuationNext: "AdminWorkQueueNextPage",
      outcomes: "AdminWorkQueueOutcomes",
    },
    responses: ["200", "400", "401", "403", "503"],
    errorCodes: {
      400: ["invalid_request"],
      401: ["unauthenticated"],
      403: ["forbidden"],
      503: ["dependency_unavailable"],
    },
    parameters: ["QueueStatus", "MinAgeHours", "MaxAgeHours", "Limit", "Cursor"],
  },
];
const CANDIDATE_ADMIN_WORKSPACE_PARAMETERS = [
  "Cursor",
  "Limit",
  "MaxAgeHours",
  "MinAgeHours",
  "OrderId",
  "OrganizationName",
  "QueueStatus",
  "TenantId",
];
const CANDIDATE_ADMIN_WORKSPACE_SCHEMAS = [
  "FulfillmentStatus",
  "OrderStatus",
  "OrderSummary",
  "Organization",
  "OrganizationPage",
  "Problem",
  "QueuePage",
  "QueueRow",
  "QueueStatus",
  "TenantId",
  "Workspace",
];
const CANDIDATE_ADMIN_WORKSPACE_EXAMPLE_SCHEMAS = {
  OrganizationSearchMixedCase: "OrganizationPage",
  OrderLookupOrganization: "Organization",
  NotFoundProblem: "Problem",
  AdminWorkspaceEmpty: "Workspace",
  AdminWorkspaceRecent: "Workspace",
  AdminWorkQueueFirstPage: "QueuePage",
  AdminWorkQueueNextPage: "QueuePage",
  AdminWorkQueueOutcomes: "QueuePage",
  InvalidRequestProblem: "Problem",
  UnauthenticatedProblem: "Problem",
  ForbiddenProblem: "Problem",
  UnavailableProblem: "Problem",
};
const CANDIDATE_ADMIN_WORKSPACE_RESPONSE_COMPONENTS = {
  400: "ValidationProblem",
  401: "Unauthenticated",
  403: "Forbidden",
  404: "NotFound",
  503: "Unavailable",
};
const ADMIN_WORKSPACE_FIXTURES = [
  "example-admin-organization-search.json",
  "example-admin-order-lookup.json",
  "example-admin-order-lookup-no-match.json",
  "example-admin-workspace-empty.json",
  "example-admin-workspace-recent.json",
  "example-admin-work-queue-first.json",
  "example-admin-work-queue-next.json",
  "example-admin-work-queue-outcomes.json",
];
const CANDIDATE_ADMIN_WORKSPACE_PROBLEMS = [
  ["InvalidRequestProblem", 400, "invalid_request"],
  ["UnauthenticatedProblem", 401, "unauthenticated"],
  ["ForbiddenProblem", 403, "forbidden"],
  ["NotFoundProblem", 404, "not_found"],
  ["UnavailableProblem", 503, "dependency_unavailable"],
];
const CANDIDATE_ORGANIZATION_NAME_PATTERN = "^\\s*\\S[\\s\\S]{0,98}\\S\\s*$";
const CANDIDATE_UTC_DATE_TIME_PATTERN =
  "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\\.[0-9]{1,9})?Z$";
const CANDIDATE_PROBLEM_ALLOWED_FIELDS = ["type", "title", "status", "code", "detail", "instance"];
const CANDIDATE_PROBLEM_TYPE_PREFIX = `${FROZEN_PUBLIC_SERVERS[0].url}/problems/`;
const CANDIDATE_PROBLEM_INSTANCE_PATTERN =
  /^\/v1\/admin\/commerce(?:\/[A-Za-z0-9][A-Za-z0-9._~-]*)+$/u;
const CANDIDATE_UTC_TIMESTAMP_PARTS = /^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.(\d{1,9}))?Z$/u;
const EMBEDDED_UUID = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/iu;
const CANDIDATE_UNSAFE_PROBLEM_TEXT =
  /Exception|\bat [A-Z][\w.]+\b|stack trace|inner exception|connection string|secret|password|https?:\/\//iu;

function candidateCompareText(left, right) {
  return left < right ? -1 : left > right ? 1 : 0;
}

function candidateCompareOrganizations(left, right) {
  return (
    candidateCompareText(left.displayName.toLowerCase(), right.displayName.toLowerCase()) ||
    candidateCompareText(left.tenantId, right.tenantId)
  );
}

function candidateUtcInstantNanoseconds(value, label = "UTC timestamp") {
  assert.equal(typeof value, "string", `${label} must be a string`);
  const match = CANDIDATE_UTC_TIMESTAMP_PARTS.exec(value);
  assert.ok(
    match,
    `${label} must be an RFC 3339 UTC timestamp ending in Z with at most nine fractional digits; found ${JSON.stringify(value)}`,
  );
  const wholeMilliseconds = Date.parse(`${match[1]}Z`);
  assert.ok(
    Number.isFinite(wholeMilliseconds),
    `${label} must be a valid UTC date-time; found ${JSON.stringify(value)}`,
  );
  const fractionalNanoseconds = BigInt((match[2] ?? "").padEnd(9, "0"));
  return BigInt(wholeMilliseconds) * 1_000_000n + fractionalNanoseconds;
}

function candidateCompareOrderSummaries(left, right) {
  const leftInstant = candidateUtcInstantNanoseconds(left.createdAt, "order.createdAt");
  const rightInstant = candidateUtcInstantNanoseconds(right.createdAt, "order.createdAt");
  if (leftInstant !== rightInstant) {
    return leftInstant < rightInstant ? 1 : -1;
  }
  return candidateCompareText(left.orderId, right.orderId);
}

function candidateWholeHoursSince(createdAt, pageClock) {
  const ageNanoseconds =
    candidateUtcInstantNanoseconds(pageClock, "pageClock") -
    candidateUtcInstantNanoseconds(createdAt, "order.createdAt");
  const hourNanoseconds = 3_600_000_000_000n;
  const wholeHours =
    ageNanoseconds >= 0n
      ? ageNanoseconds / hourNanoseconds
      : -((-ageNanoseconds + hourNanoseconds - 1n) / hourNanoseconds);
  return Number(wholeHours);
}

function resolveCandidateParameter(document, parameter, label) {
  let current = parameter;
  const seen = new Set();
  while (
    current &&
    typeof current === "object" &&
    !Array.isArray(current) &&
    current.$ref !== undefined
  ) {
    const reference = current.$ref;
    assert.equal(
      typeof reference,
      "string",
      `${label} parameter $ref must be a string; found ${JSON.stringify(reference)}`,
    );
    assert.match(
      reference,
      /^#\//u,
      `${label} parameter $ref ${JSON.stringify(reference)} must resolve inside the validated document`,
    );
    assert.ok(!seen.has(reference), `${label} parameter $ref ${reference} is cyclic`);
    seen.add(reference);
    current = pointerValue(document, reference);
    assert.ok(
      current && typeof current === "object" && !Array.isArray(current),
      `${label} parameter $ref ${reference} does not resolve inside the validated document`,
    );
  }
  assert.ok(
    current && typeof current === "object" && !Array.isArray(current),
    `${label} must be a Parameter Object; found ${JSON.stringify(current)}`,
  );
  return current;
}

function assertPagedCursorBindingDescription(
  description,
  label,
  { filterPattern, positionPatterns },
) {
  assert.equal(typeof description, "string", `${label} must be a string`);
  for (const [pattern, term] of [
    [/\bexact operation\b/iu, "the exact operation"],
    [/\btrusted admin issuer\b/iu, "the trusted admin issuer"],
    [/\bimmutable staff subject\b/iu, "the immutable staff subject"],
    [/\beffective grant scope\b/iu, "the effective grant scope"],
    [filterPattern, "the normalized query or filters"],
    [/\bpage size\b/iu, "the page size"],
    ...positionPatterns.map((pattern) => [pattern, `the sort position pattern ${pattern}`]),
    [/\baltered\b/iu, "altered cursors"],
    [/\bexpired\b/iu, "expired cursors"],
    [/\b400 invalid_request\b/u, "the 400 invalid_request rejection"],
  ]) {
    assert.match(description, pattern, `${label} must document cursor binding to ${term}`);
  }
  for (const [pattern, term] of [
    [/\bcross-operation\b/iu, "cross-operation"],
    [/\bcross-issuer\b/iu, "cross-issuer"],
    [/\bcross-subject\b/iu, "cross-subject"],
  ]) {
    assert.match(description, pattern, `${label} must document ${term} cursor rejection`);
  }
}

function assertSanitizedCandidateProblem(value, label) {
  assert.ok(
    value && typeof value === "object" && !Array.isArray(value),
    `${label} must be a Problem object`,
  );
  for (const key of Object.keys(value)) {
    assert.ok(
      CANDIDATE_PROBLEM_ALLOWED_FIELDS.includes(key),
      `${label} must not include unexpected Problem extension field ${JSON.stringify(key)}`,
    );
  }
  assert.equal(typeof value.detail, "string", `${label} detail must be a bounded string`);
  assert.ok(
    value.detail.length > 0 && value.detail.length <= 1024,
    `${label} detail must be bounded to 1-1024 characters`,
  );
  assert.equal(typeof value.title, "string", `${label} title must be a string`);
  assert.equal(typeof value.code, "string", `${label} code must be a string`);
  assert.ok(
    PROBLEM_CODES.has(value.code),
    `${label} code must be one of the published Problem codes; found ${JSON.stringify(value.code)}`,
  );
  assert.equal(typeof value.type, "string", `${label} type must be a string`);
  const expectedType = `${CANDIDATE_PROBLEM_TYPE_PREFIX}${value.code.replaceAll("_", "-")}`;
  assert.equal(
    value.type,
    expectedType,
    `${label} type must use the public Problem URI ${expectedType}; found ${JSON.stringify(value.type)}`,
  );
  if (Object.hasOwn(value, "instance")) {
    assert.equal(typeof value.instance, "string", `${label} instance must be a string`);
    assert.match(
      value.instance,
      CANDIDATE_PROBLEM_INSTANCE_PATTERN,
      `${label} instance must be a public /v1/admin/commerce path without scheme, authority, query or fragment`,
    );
  }
  for (const [field, fieldValue] of Object.entries(value)) {
    if (typeof fieldValue !== "string") continue;
    assert.equal(
      [...fieldValue].some((character) => {
        const codePoint = character.codePointAt(0) ?? 0;
        return codePoint <= 0x1f || codePoint === 0x7f;
      }),
      false,
      `${label} ${field} must be single-line and sanitized`,
    );
    assert.doesNotMatch(fieldValue, EMBEDDED_UUID, `${label} ${field} must not reveal identifiers`);
  }
  for (const field of ["title", "detail"]) {
    assert.doesNotMatch(
      value[field],
      CANDIDATE_UNSAFE_PROBLEM_TEXT,
      `${label} ${field} must be sanitized without internal diagnostics, secrets or URLs`,
    );
  }
}

export function verifyCommerceAdminWorkspace({ root } = {}) {
  assert.equal(
    typeof root,
    "string",
    "verifyCommerceAdminWorkspace requires a contracts/commerce root path",
  );
  const http = path.join(root, "http/v1");
  const examples = path.join(root, "examples/v1");
  const admin = parse(fs.readFileSync(path.join(http, ADMIN_OPENAPI_FILE), "utf8"));
  const customer = parse(fs.readFileSync(path.join(http, "customer.openapi.yaml"), "utf8"));
  const topology = parseTopologyJson(
    fs.readFileSync(path.join(http, "edge-topology.json"), "utf8"),
  );
  const candidate = admin;
  const liveAdmin = admin;

  assert.equal(admin.openapi, "3.1.0", "admin OpenAPI must use 3.1.0");
  assert.equal(
    admin.info?.version,
    "1.0.0",
    `admin info.version must be 1.0.0; found ${JSON.stringify(admin.info?.version)}`,
  );
  assert.match(
    typeof admin.info?.title === "string" ? admin.info.title : "",
    /Commerce admin gateway API/u,
    "admin info.title must identify the staff gateway contract",
  );
  const adminDescription =
    typeof admin.info?.description === "string" ? admin.info.description : "";
  assert.doesNotMatch(
    adminDescription,
    /\bcandidate\b/iu,
    "admin info.description must describe the live contract, not a candidate",
  );
  assert.match(
    adminDescription,
    /primary staff grant/u,
    "admin info.description must document the primary staff grant behavior",
  );
  assert.match(
    adminDescription,
    /bounded discovery exception/u,
    "admin info.description must document the bounded discovery exception",
  );
  assert.match(
    adminDescription,
    /five existing staff routes/u,
    "admin info.description must document the tenant-grant behavior for the five existing routes",
  );
  assertPagedCursorBindingDescription(adminDescription, "admin info.description", {
    filterPattern: /\bnormalized query or filters\b/iu,
    positionPatterns: [
      /\bname sort position\b/iu,
      /\bfirst-page reference clock\b/iu,
      /\border position\b/iu,
    ],
  });
  assert.deepEqual(
    admin.security,
    [{ bearerAuth: [] }],
    "admin document security must require exactly bearerAuth",
  );
  assertNoWebhooks(admin, "admin");
  assertLocalReferenceBoundary(admin, "admin");
  assertFrozenEdgeOrigin(admin, "admin");
  assertBearerAuthScheme(admin, "admin");
  assert.ok(
    admin.components?.schemas?.Problem,
    "admin must define components.schemas.Problem before mounted examples are checked",
  );

  const legacyAdminOperations = [
    ["get", "/v1/admin/commerce/tenants/{tenantId}/orders", "listAdminCommerceOrders"],
    ["get", "/v1/admin/commerce/tenants/{tenantId}/catalog", "getAdminCommerceCatalog"],
    ["get", "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}", "getAdminCommerceOrder"],
    [
      "post",
      "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision",
      "decideAdminCommerceOrder",
    ],
    [
      "post",
      "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence",
      "recordAdminPlacementEvidence",
    ],
  ];
  const adminOperations = operationsOf(admin, "admin");
  const customerOperations = operationsOf(customer, "customer");
  const workspaceOperationIds = new Set(
    CANDIDATE_ADMIN_WORKSPACE_OPERATIONS.map((entry) => entry.operationId),
  );
  const candidateOperations = adminOperations.filter(({ operation }) =>
    workspaceOperationIds.has(operation.operationId),
  );
  const allOperationIds = [...adminOperations, ...customerOperations].map(
    ({ operation }) => operation.operationId,
  );
  assert.equal(
    new Set(allOperationIds).size,
    allOperationIds.length,
    "public operationIds must be unique",
  );
  assert.equal(
    customerOperations.length,
    6,
    `customer must expose exactly six frozen operations; found ${customerOperations.length}`,
  );
  assert.equal(
    topology.routes.length,
    15,
    `edge topology must expose exactly fifteen routes; found ${topology.routes.length}`,
  );
  for (const [method, route, operationId] of legacyAdminOperations) {
    const match = adminOperations.find(({ operation }) => operation.operationId === operationId);
    assert.ok(match, `admin must retain the existing operation ${operationId}`);
    assert.equal(
      match.method,
      method,
      `${operationId} must remain ${method.toUpperCase()} ${route}`,
    );
    assert.equal(match.route, route, `${operationId} must keep its live path ${route}`);
    assert.ok(
      topology.routes.some(
        (entry) =>
          entry.edge === "admin" &&
          entry.method === method.toUpperCase() &&
          entry.path === route &&
          entry.operationId === operationId &&
          entry.clusterId === "orders-v1",
      ),
      `existing operation ${operationId} must remain in edge-topology.json`,
    );
  }
  for (const { method, route, operation } of adminOperations) {
    const expected = CANDIDATE_ADMIN_WORKSPACE_OPERATIONS.find(
      (entry) => entry.operationId === operation.operationId,
    );
    if (expected) {
      const operationLabel = `admin operation ${operation.operationId} (${method.toUpperCase()} ${route})`;
      assert.equal(
        method,
        "get",
        `${operationLabel} must be GET; all four new Admin workspace operations are read-only GETs`,
      );
      assert.equal(
        route,
        expected.path,
        `${operationLabel} must keep the approved path ${expected.path}`,
      );
      assert.ok(
        topology.routes.some(
          (liveRoute) =>
            liveRoute.edge === "admin" &&
            liveRoute.method === "GET" &&
            liveRoute.path === route &&
            liveRoute.operationId === operation.operationId &&
            liveRoute.clusterId === "orders-v1",
        ),
        `admin operation ${operation.operationId} must appear in edge-topology.json`,
      );
      continue;
    }
    const legacy = legacyAdminOperations.some(
      ([legacyMethod, legacyRoute, legacyOperationId]) =>
        legacyMethod === method &&
        legacyRoute === route &&
        legacyOperationId === operation.operationId,
    );
    assert.ok(
      legacy,
      `admin path ${method.toUpperCase()} ${route} is outside the approved nine-operation Admin v1 scope`,
    );
  }
  assert.equal(
    adminOperations.length,
    legacyAdminOperations.length + CANDIDATE_ADMIN_WORKSPACE_OPERATIONS.length,
    `admin must expose exactly the five existing and ${CANDIDATE_ADMIN_WORKSPACE_OPERATIONS.length} workspace operations; found ${adminOperations.length}`,
  );
  assert.equal(
    candidateOperations.length,
    CANDIDATE_ADMIN_WORKSPACE_OPERATIONS.length,
    `admin must expose exactly ${CANDIDATE_ADMIN_WORKSPACE_OPERATIONS.length} workspace GET operations; found ${candidateOperations.length}`,
  );
  for (const expected of CANDIDATE_ADMIN_WORKSPACE_OPERATIONS) {
    const pathItem = candidate.paths?.[expected.path];
    assert.ok(
      pathItem && typeof pathItem === "object" && !Array.isArray(pathItem),
      `candidate path ${expected.path} must exist`,
    );
    const operation = pathItem[expected.method];
    assert.ok(
      operation,
      `candidate operation ${expected.operationId} must be GET ${expected.path}`,
    );
    const operationLabel = `candidate operation ${expected.operationId} (GET ${expected.path})`;
    assert.equal(
      Object.hasOwn(pathItem, "parameters"),
      false,
      `${operationLabel} must not inherit Path Item parameters; declare every effective parameter on the operation (found ${JSON.stringify(pathItem.parameters)})`,
    );
    assert.equal(operation.operationId, expected.operationId, `${operationLabel} operationId`);
    assert.equal(
      operation["x-required-permission"],
      "CommerceOrdersRead",
      `${operationLabel} must require CommerceOrdersRead`,
    );
    assert.ok(
      Array.isArray(operation.tags) && operation.tags.length > 0,
      `${operationLabel} must declare a tag`,
    );
    if (expected.operationId === "searchAdminCommerceOrganizations") {
      assertPagedCursorBindingDescription(operation.description, `${operationLabel} description`, {
        filterPattern: /\bnormalized trimmed query\b/iu,
        positionPatterns: [/\bname sort position\b/iu],
      });
    }
    if (expected.operationId === "resolveAdminCommerceOrder") {
      assert.match(
        operation.description,
        /\bidentical sanitized 404 not_found\b/iu,
        `${operationLabel} description must document the identical sanitized 404 for unknown and out-of-scope orders`,
      );
    }
    if (expected.operationId === "listAdminCommerceOrderWorkQueue") {
      assertPagedCursorBindingDescription(operation.description, `${operationLabel} description`, {
        filterPattern: /\bnormalized filters\b/iu,
        positionPatterns: [/\bfirst-page reference clock\b/iu, /\border position\b/iu],
      });
      assert.match(
        operation.description,
        /minAgeHours\s*<=\s*maxAgeHours/u,
        `${operationLabel} description must document minAgeHours <= maxAgeHours`,
      );
      assert.match(
        operation.description,
        /minAgeHours\s*>\s*maxAgeHours[\s\S]*400 invalid_request/u,
        `${operationLabel} description must state minAgeHours > maxAgeHours returns 400 invalid_request`,
      );
    }
    assertNoOperationCallbacks(operationLabel, operation);
    if (Object.hasOwn(operation, "security")) {
      assert.deepEqual(
        operation.security,
        [{ bearerAuth: [] }],
        `${operationLabel} must require exactly bearerAuth when it declares operation security`,
      );
    }

    const parameterRefs = (operation.parameters ?? []).map((parameter) => parameter.$ref);
    const expectedRefs = expected.parameters.map(
      (parameter) => `#/components/parameters/${parameter}`,
    );
    assert.deepEqual(
      parameterRefs,
      expectedRefs,
      `${operationLabel} parameters must be exactly ${JSON.stringify(expectedRefs)}; found ${JSON.stringify(parameterRefs)}`,
    );
    const effectiveParameters = (operation.parameters ?? []).map((parameter, index) =>
      resolveCandidateParameter(candidate, parameter, `${operationLabel} parameter ${index}`),
    );
    const effectiveParameterKeys = effectiveParameters.map(
      (parameter) => `${parameter.in}:${parameter.name}`,
    );
    assert.equal(
      new Set(effectiveParameterKeys).size,
      effectiveParameterKeys.length,
      `${operationLabel} effective parameters must have unique name and location pairs`,
    );

    const declaredStatuses = Object.keys(operation.responses ?? {}).sort();
    const expectedStatuses = [...expected.responses].sort();
    assert.deepEqual(
      declaredStatuses,
      expectedStatuses,
      `${operationLabel} responses must be exactly ${JSON.stringify(expectedStatuses)}; found ${JSON.stringify(declaredStatuses)}`,
    );

    const success = resolveResponseObject(
      candidate,
      operation.responses["200"],
      `${operationLabel} 200 success response`,
    );
    assert.deepEqual(
      Object.keys(success.content ?? {}),
      ["application/json"],
      `${operationLabel} 200 success content must be exactly application/json`,
    );
    assert.equal(
      success.content["application/json"]?.schema?.$ref,
      `#/components/schemas/${expected.successSchema}`,
      `${operationLabel} 200 success schema must reference ${expected.successSchema}`,
    );
    const successExamples = success.content["application/json"]?.examples;
    assert.ok(
      successExamples && typeof successExamples === "object" && !Array.isArray(successExamples),
      `${operationLabel} 200 success response must mount examples`,
    );
    assert.deepEqual(
      Object.keys(successExamples).sort(),
      Object.keys(expected.successExamples).sort(),
      `${operationLabel} 200 success example slots must be exactly ${JSON.stringify(Object.keys(expected.successExamples).sort())}`,
    );
    for (const [slot, exampleName] of Object.entries(expected.successExamples)) {
      assert.equal(
        successExamples[slot]?.$ref,
        `#/components/examples/${exampleName}`,
        `${operationLabel} 200 example ${slot} must reference ${exampleName}`,
      );
    }

    for (const [status, codes] of Object.entries(expected.errorCodes)) {
      const mountedResponse = operation.responses?.[status];
      assert.equal(
        mountedResponse?.$ref,
        `#/components/responses/${CANDIDATE_ADMIN_WORKSPACE_RESPONSE_COMPONENTS[status]}`,
        `${operationLabel} Problem response ${status} must mount its frozen response component`,
      );
      const response = resolveResponseObject(
        candidate,
        mountedResponse,
        `${operationLabel} Problem response ${status}`,
      );
      assert.deepEqual(
        Object.keys(response.content ?? {}),
        ["application/problem+json"],
        `${operationLabel} Problem response ${status} content must be exactly application/problem+json`,
      );
      const media = response.content["application/problem+json"];
      assert.equal(
        media?.schema?.$ref,
        "#/components/schemas/Problem",
        `${operationLabel} Problem response ${status} must mount the Problem schema`,
      );
      const problemExamples = media?.examples;
      assert.ok(
        problemExamples &&
          typeof problemExamples === "object" &&
          !Array.isArray(problemExamples) &&
          Object.keys(problemExamples).length > 0,
        `${operationLabel} Problem response ${status} must mount at least one example`,
      );
      const mountedCodes = new Set();
      for (const [slot, example] of Object.entries(problemExamples)) {
        const label = `${operationLabel} Problem response ${status} example ${slot}`;
        const value = resolveExampleValue(candidate, example, label);
        assert.ok(
          value !== null && typeof value === "object" && !Array.isArray(value),
          `${label} value must be a Problem object`,
        );
        assert.equal(
          value.status,
          Number(status),
          `${label} status must equal the mounted response status ${status}; found ${JSON.stringify(value.status)}`,
        );
        assert.equal(typeof value.code, "string", `${label} code must be a string`);
        assertMatches(candidate, candidate.components?.schemas?.Problem, value, label);
        assertSanitizedCandidateProblem(value, label);
        mountedCodes.add(value.code);
      }
      const expectedCodes = [...new Set(codes)].sort();
      assert.deepEqual(
        [...mountedCodes].sort(),
        expectedCodes,
        `${operationLabel} Problem response ${status} must advertise exactly ${JSON.stringify(expectedCodes)}; mounted ${JSON.stringify([...mountedCodes].sort())}`,
      );
    }
  }

  assert.deepEqual(
    Object.keys(candidate.components?.responses ?? {}).sort(),
    ["Conflict", "Forbidden", "NotFound", "Unauthenticated", "Unavailable", "ValidationProblem"],
    "admin response components must keep the reachable Problem responses and the existing Conflict response",
  );
  const parameters = candidate.components?.parameters ?? {};
  assert.deepEqual(
    Object.keys(parameters).sort(),
    CANDIDATE_ADMIN_WORKSPACE_PARAMETERS,
    `candidate parameters must be exactly ${JSON.stringify(CANDIDATE_ADMIN_WORKSPACE_PARAMETERS)}; found ${JSON.stringify(Object.keys(parameters).sort())}`,
  );
  for (const parameterName of ["TenantId", "OrderId"]) {
    assert.deepEqual(
      parameters[parameterName],
      liveAdmin.components?.parameters?.[parameterName],
      `candidate parameter ${parameterName} must match live admin ${parameterName} exactly`,
    );
  }
  const limitParameter = parameters.Limit;
  assert.equal(limitParameter?.name, "limit", "candidate Limit parameter name");
  assert.equal(limitParameter?.in, "query", "candidate Limit parameter location");
  assert.equal(
    limitParameter?.required ?? false,
    false,
    "candidate Limit parameter must be optional",
  );
  assert.equal(
    limitParameter?.schema?.type,
    "integer",
    "candidate Limit parameter schema type must be integer",
  );
  const limitSchema = limitParameter?.schema;
  assert.equal(
    limitSchema?.minimum,
    1,
    `candidate limit minimum must be 1; found ${JSON.stringify(limitSchema?.minimum)}`,
  );
  assert.equal(
    limitSchema?.maximum,
    100,
    `candidate limit maximum must be 100; found ${JSON.stringify(limitSchema?.maximum)}`,
  );
  assert.equal(
    limitSchema?.default,
    25,
    `candidate limit default must be 25; found ${JSON.stringify(limitSchema?.default)}`,
  );
  const cursorParameter = parameters.Cursor;
  assert.equal(cursorParameter?.name, "cursor", "candidate Cursor parameter name");
  assert.equal(cursorParameter?.in, "query", "candidate Cursor parameter location");
  assert.equal(
    cursorParameter?.required ?? false,
    false,
    "candidate Cursor parameter must be optional",
  );
  assert.equal(
    cursorParameter?.schema?.type,
    "string",
    "candidate Cursor parameter schema type must be string",
  );
  const cursorSchema = cursorParameter?.schema;
  assert.equal(
    cursorSchema?.minLength,
    1,
    `candidate cursor minLength must be 1; found ${JSON.stringify(cursorSchema?.minLength)}`,
  );
  assert.equal(
    cursorSchema?.maxLength,
    512,
    `candidate cursor maxLength must be 512; found ${JSON.stringify(cursorSchema?.maxLength)}`,
  );
  const organizationNameParameter = parameters.OrganizationName;
  assert.equal(
    organizationNameParameter?.name,
    "name",
    "candidate OrganizationName parameter name",
  );
  assert.equal(
    organizationNameParameter?.in,
    "query",
    "candidate OrganizationName parameter location",
  );
  assert.equal(
    organizationNameParameter?.required,
    true,
    "candidate OrganizationName parameter must be required",
  );
  assert.equal(
    organizationNameParameter?.schema?.type,
    "string",
    "candidate OrganizationName schema type must be string",
  );
  assert.equal(
    organizationNameParameter?.schema?.minLength,
    2,
    `candidate name minLength must be 2; found ${JSON.stringify(organizationNameParameter?.schema?.minLength)}`,
  );
  assert.equal(
    organizationNameParameter?.schema?.maxLength,
    100,
    `candidate name maxLength must be 100; found ${JSON.stringify(organizationNameParameter?.schema?.maxLength)}`,
  );
  assert.equal(
    organizationNameParameter?.schema?.pattern,
    CANDIDATE_ORGANIZATION_NAME_PATTERN,
    `candidate OrganizationName schema pattern must enforce trimmed 2-100 characters; found ${JSON.stringify(organizationNameParameter?.schema?.pattern)}`,
  );
  assert.ok(
    schemaErrors(organizationNameParameter.schema, " a ", "$", new Set(), candidate).length > 0,
    "candidate OrganizationName schema must reject a space-padded one-character name",
  );
  assert.deepEqual(
    schemaErrors(organizationNameParameter.schema, " ab ", "$", new Set(), candidate),
    [],
    "candidate OrganizationName schema must accept a two-character name with surrounding whitespace",
  );
  const queueStatusParameter = parameters.QueueStatus;
  assert.equal(queueStatusParameter?.name, "status", "candidate QueueStatus parameter name");
  assert.equal(queueStatusParameter?.in, "query", "candidate QueueStatus parameter location");
  assert.equal(
    queueStatusParameter?.required ?? false,
    false,
    "candidate QueueStatus parameter must be optional",
  );
  assert.equal(
    queueStatusParameter?.schema?.$ref,
    "#/components/schemas/QueueStatus",
    "candidate QueueStatus parameter must reference QueueStatus",
  );
  for (const [component, name, otherBound] of [
    ["MinAgeHours", "minAgeHours", "maxAgeHours"],
    ["MaxAgeHours", "maxAgeHours", "minAgeHours"],
  ]) {
    const parameter = parameters[component];
    assert.equal(parameter?.name, name, `candidate ${component} parameter name`);
    assert.equal(parameter?.in, "query", `candidate ${component} parameter location`);
    assert.equal(
      parameter?.required ?? false,
      false,
      `candidate ${component} parameter must be optional`,
    );
    assert.equal(
      parameter?.schema?.type,
      "integer",
      `candidate ${component} schema type must be integer`,
    );
    assert.equal(
      parameter?.schema?.minimum,
      0,
      `candidate ${name} minimum must be 0; found ${JSON.stringify(parameter?.schema?.minimum)}`,
    );
    assert.equal(
      parameter?.schema?.maximum,
      8760,
      `candidate ${name} maximum must be 8760; found ${JSON.stringify(parameter?.schema?.maximum)}`,
    );
    assert.match(
      parameter?.description ?? "",
      /\b400 invalid_request\b/u,
      `candidate ${component} description must document its inverted-bound 400 invalid_request rejection`,
    );
    assert.match(
      parameter?.description ?? "",
      new RegExp(`\\b${otherBound}\\b`, "u"),
      `candidate ${component} description must reference ${otherBound}`,
    );
  }

  const schemas = candidate.components?.schemas ?? {};
  for (const schemaName of CANDIDATE_ADMIN_WORKSPACE_SCHEMAS) {
    assert.ok(
      schemas[schemaName] && typeof schemas[schemaName] === "object",
      `admin schema ${schemaName} must exist`,
    );
  }
  assert.equal(
    schemas.Problem.additionalProperties,
    true,
    "admin Problem schema must retain additionalProperties true",
  );
  assert.equal(schemas.OrderStatus?.type, "string", "candidate OrderStatus must be a string enum");
  assert.deepEqual(
    schemas.OrderStatus?.enum,
    liveAdmin.components?.schemas?.OrderStatus?.enum,
    "candidate OrderStatus enum must match live admin OrderStatus",
  );
  assert.deepEqual(
    schemas.FulfillmentStatus?.enum,
    liveAdmin.components?.schemas?.Fulfillment?.properties?.status?.enum,
    "candidate FulfillmentStatus enum must match live admin fulfillment status enum",
  );
  assert.deepEqual(
    schemas.Problem,
    liveAdmin.components?.schemas?.Problem,
    "candidate Problem must match live admin Problem schema exactly",
  );

  function assertClosedCandidateObject(schema, required, properties, label) {
    assert.ok(
      schema && typeof schema === "object" && !Array.isArray(schema),
      `${label} schema must exist`,
    );
    assert.equal(schema.type, "object", `${label} must be an object schema`);
    assert.equal(
      schema.additionalProperties,
      false,
      `${label} must reject unknown properties with additionalProperties false`,
    );
    assert.deepEqual(
      [...(schema.required ?? [])].sort(),
      [...required].sort(),
      `${label} required properties must be exactly ${JSON.stringify(required)}; found ${JSON.stringify(schema.required)}`,
    );
    assert.deepEqual(
      Object.keys(schema.properties ?? {}).sort(),
      [...properties].sort(),
      `${label} properties must be exactly ${JSON.stringify(properties)}; found ${JSON.stringify(Object.keys(schema.properties ?? {}).sort())}`,
    );
  }

  function assertCandidateUuidSchema(schema, label) {
    assert.equal(schema?.type, "string", `${label} must be a string UUID`);
    assert.equal(schema?.format, "uuid", `${label} must declare format uuid`);
    assert.equal(
      schema?.pattern,
      "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
      `${label} must enforce lowercase canonical UUIDs`,
    );
  }

  function assertCandidateNullableUuid(schema, label) {
    assert.ok(
      Array.isArray(schema?.oneOf) && schema.oneOf.length === 2,
      `${label} must be UUID or null`,
    );
    const uuidBranch = schema.oneOf.find((branch) => branch?.type === "string");
    const nullBranch = schema.oneOf.find((branch) => branch?.type === "null");
    assert.ok(
      uuidBranch && nullBranch,
      `${label} must declare one UUID branch and one null branch`,
    );
    assertCandidateUuidSchema(uuidBranch, `${label} UUID branch`);
  }

  assertClosedCandidateObject(
    schemas.Organization,
    ["tenantId", "displayName"],
    ["tenantId", "displayName"],
    "candidate Organization",
  );
  assert.equal(
    schemas.Organization.properties.tenantId?.$ref,
    "#/components/schemas/TenantId",
    "candidate Organization.tenantId must reference TenantId",
  );
  assert.equal(
    schemas.Organization.properties.displayName?.type,
    "string",
    "candidate Organization.displayName must be a string",
  );
  assert.equal(
    schemas.Organization.properties.displayName?.minLength,
    1,
    "candidate Organization.displayName must be nonempty",
  );
  assertClosedCandidateObject(
    schemas.OrganizationPage,
    ["items", "nextCursor"],
    ["items", "nextCursor"],
    "candidate OrganizationPage",
  );
  assert.equal(
    schemas.OrganizationPage.properties.items?.type,
    "array",
    "candidate OrganizationPage.items must be an array",
  );
  assert.equal(
    schemas.OrganizationPage.properties.items?.maxItems,
    100,
    "candidate OrganizationPage.items maxItems must be 100",
  );
  assert.equal(
    schemas.OrganizationPage.properties.items?.items?.$ref,
    "#/components/schemas/Organization",
    "candidate OrganizationPage.items must contain Organization",
  );
  assertClosedCandidateObject(
    schemas.OrderSummary,
    ["orderId", "subscriptionId", "status", "createdAt", "fulfillmentStatus"],
    ["orderId", "subscriptionId", "status", "createdAt", "fulfillmentStatus"],
    "candidate OrderSummary",
  );
  assertCandidateUuidSchema(
    schemas.OrderSummary.properties.orderId,
    "candidate OrderSummary.orderId",
  );
  assertCandidateNullableUuid(
    schemas.OrderSummary.properties.subscriptionId,
    "candidate OrderSummary.subscriptionId",
  );
  assert.equal(
    schemas.OrderSummary.properties.status?.$ref,
    "#/components/schemas/OrderStatus",
    "candidate OrderSummary.status must reference OrderStatus",
  );
  assert.equal(
    schemas.OrderSummary.properties.createdAt?.format,
    "date-time",
    "candidate OrderSummary.createdAt must be a date-time",
  );
  assert.equal(
    schemas.OrderSummary.properties.createdAt?.pattern,
    CANDIDATE_UTC_DATE_TIME_PATTERN,
    `candidate OrderSummary.createdAt must enforce RFC 3339 UTC timestamps ending in Z with pattern ${CANDIDATE_UTC_DATE_TIME_PATTERN}; found ${JSON.stringify(schemas.OrderSummary.properties.createdAt?.pattern)}`,
  );
  assert.match(
    schemas.OrderSummary.properties.createdAt?.description ?? "",
    /\bUTC\b[\s\S]*\bZ\b/u,
    "candidate OrderSummary.createdAt description must state RFC 3339 UTC ending in Z",
  );
  assert.deepEqual(
    schemaErrors(
      schemas.OrderSummary.properties.createdAt,
      "2026-11-23T19:30:00Z",
      "$",
      new Set(),
      candidate,
    ),
    [],
    "candidate OrderSummary.createdAt schema must accept a UTC Z timestamp",
  );
  assert.ok(
    schemaErrors(
      schemas.OrderSummary.properties.createdAt,
      "2026-11-23T20:30:00+01:00",
      "$",
      new Set(),
      candidate,
    ).length > 0,
    "candidate OrderSummary.createdAt schema must reject non-UTC offsets",
  );
  assert.ok(
    Array.isArray(schemas.OrderSummary.properties.fulfillmentStatus?.oneOf) &&
      schemas.OrderSummary.properties.fulfillmentStatus.oneOf.length === 2 &&
      schemas.OrderSummary.properties.fulfillmentStatus.oneOf.some(
        (branch) => branch?.$ref === "#/components/schemas/FulfillmentStatus",
      ) &&
      schemas.OrderSummary.properties.fulfillmentStatus.oneOf.some(
        (branch) => branch?.type === "null",
      ),
    "candidate OrderSummary.fulfillmentStatus must be FulfillmentStatus or null",
  );
  assert.equal(schemas.QueueStatus?.type, "string", "candidate QueueStatus must be a string enum");
  assert.deepEqual(
    schemas.QueueStatus?.enum,
    ["awaiting_approval", "paid_not_ready", "activation_failed"],
    "candidate QueueStatus enum must contain the three approved queue states",
  );
  assertClosedCandidateObject(
    schemas.QueueRow,
    ["organization", "order", "queueStatus"],
    ["organization", "order", "queueStatus"],
    "candidate QueueRow",
  );
  assert.equal(
    schemas.QueueRow.properties.organization?.$ref,
    "#/components/schemas/Organization",
    "candidate QueueRow.organization must reference Organization",
  );
  assert.equal(
    schemas.QueueRow.properties.order?.$ref,
    "#/components/schemas/OrderSummary",
    "candidate QueueRow.order must reference OrderSummary",
  );
  assert.equal(
    schemas.QueueRow.properties.queueStatus?.$ref,
    "#/components/schemas/QueueStatus",
    "candidate QueueRow.queueStatus must reference QueueStatus",
  );
  assertClosedCandidateObject(
    schemas.QueuePage,
    ["items", "nextCursor"],
    ["items", "nextCursor"],
    "candidate QueuePage",
  );
  assert.equal(
    schemas.QueuePage.properties.items?.maxItems,
    100,
    "candidate QueuePage.items maxItems must be 100",
  );
  assert.equal(
    schemas.QueuePage.properties.items?.items?.$ref,
    "#/components/schemas/QueueRow",
    "candidate QueuePage.items must contain QueueRow",
  );
  for (const pageSchema of [schemas.OrganizationPage, schemas.QueuePage]) {
    const nextCursor = pageSchema.properties.nextCursor;
    assert.ok(
      Array.isArray(nextCursor?.oneOf) &&
        nextCursor.oneOf.some(
          (branch) =>
            branch?.type === "string" && branch.minLength === 1 && branch.maxLength === 512,
        ) &&
        nextCursor.oneOf.some((branch) => branch?.type === "null"),
      "candidate page nextCursor must be a string of 1-512 characters or null",
    );
  }
  assertClosedCandidateObject(
    schemas.Workspace,
    ["organization", "recentOrders"],
    ["organization", "recentOrders"],
    "candidate Workspace",
  );
  assert.equal(
    schemas.Workspace.properties.organization?.$ref,
    "#/components/schemas/Organization",
    "candidate Workspace.organization must reference Organization",
  );
  assert.equal(
    schemas.Workspace.properties.recentOrders?.maxItems,
    10,
    `candidate recentOrders maxItems must be 10; found ${JSON.stringify(schemas.Workspace.properties.recentOrders?.maxItems)}`,
  );
  assert.equal(
    schemas.Workspace.properties.recentOrders?.items?.$ref,
    "#/components/schemas/OrderSummary",
    "candidate Workspace.recentOrders must contain OrderSummary",
  );
  const candidatePropertyNames = collectPropertyNames({
    Organization: schemas.Organization,
    OrganizationPage: schemas.OrganizationPage,
    OrderSummary: schemas.OrderSummary,
    QueuePage: schemas.QueuePage,
    QueueRow: schemas.QueueRow,
    QueueStatus: schemas.QueueStatus,
    Workspace: schemas.Workspace,
  });
  for (const forbidden of [
    "approval",
    "audit",
    "actorId",
    "checkoutUrl",
    "connectionString",
    "desiredRevision",
    "evidenceReference",
    "license",
    "payment",
    "provider",
    "secretReference",
    "total",
  ]) {
    assert.equal(
      candidatePropertyNames.has(forbidden),
      false,
      `candidate summary schemas must not expose ${forbidden}`,
    );
  }

  const candidateExamples = candidate.components?.examples ?? {};
  const exampleValues = new Map();
  for (const [exampleName, schemaName] of Object.entries(
    CANDIDATE_ADMIN_WORKSPACE_EXAMPLE_SCHEMAS,
  )) {
    const example = candidateExamples[exampleName];
    assert.ok(
      example && typeof example === "object" && !Array.isArray(example),
      `candidate example ${exampleName} must be an Example Object`,
    );
    assert.equal(
      Object.hasOwn(example, "externalValue"),
      false,
      `candidate example ${exampleName} must not use externalValue`,
    );
    assert.ok(
      Object.hasOwn(example, "value"),
      `candidate example ${exampleName} must mount an inline value`,
    );
    assertMatches(
      candidate,
      { $ref: `#/components/schemas/${schemaName}` },
      example.value,
      `candidate example ${exampleName}`,
    );
    if (schemaName === "Problem") {
      assertSanitizedCandidateProblem(example.value, `candidate example ${exampleName}`);
      assert.equal(
        PROBLEM_CODES.get(example.value.code),
        example.value.status,
        `candidate example ${exampleName} status must match code ${example.value.code}`,
      );
    }
    exampleValues.set(exampleName, example.value);
  }

  const exampleFiles = fs.readdirSync(examples);
  const missingWorkspaceFixtures = ADMIN_WORKSPACE_FIXTURES.filter(
    (file) => !exampleFiles.includes(file),
  );
  const remainingCandidateFixtures = exampleFiles.filter(
    (file) => file.startsWith("candidate-") && file.endsWith(".json"),
  );
  assert.deepEqual(
    [missingWorkspaceFixtures, remainingCandidateFixtures],
    [[], []],
    `admin workspace fixtures must be present as ${JSON.stringify(ADMIN_WORKSPACE_FIXTURES)}; missing ${JSON.stringify(missingWorkspaceFixtures)}, remaining candidate fixtures ${JSON.stringify(remainingCandidateFixtures)}`,
  );

  function readCandidateFixture(file) {
    const value = JSON.parse(fs.readFileSync(path.join(examples, file), "utf8"));
    assert.ok(
      value && typeof value === "object" && !Array.isArray(value),
      `candidate fixture ${file} must be a JSON object`,
    );
    return value;
  }

  const searchFixture = readCandidateFixture("example-admin-organization-search.json");
  assert.equal(
    searchFixture.kind,
    "adminOrganizationSearch",
    "admin search fixture kind must be adminOrganizationSearch",
  );
  assert.deepEqual(
    Object.keys(searchFixture).sort(),
    ["kind", "page", "request"],
    "candidate search fixture fields",
  );
  assert.deepEqual(
    Object.keys(searchFixture.request ?? {}).sort(),
    ["name"],
    "candidate search fixture request must carry only the name query",
  );
  const searchName = searchFixture.request.name;
  assert.equal(typeof searchName, "string", "candidate search fixture name must be a string");
  assert.equal(
    searchName,
    searchName.trim(),
    "candidate search fixture request name must be trimmed",
  );
  assert.ok(
    searchName.length >= 2 && searchName.length <= 100,
    "candidate search fixture request name must be 2-100 characters",
  );
  assert.notEqual(
    searchName,
    searchName.toLowerCase(),
    "candidate search fixture request name must exercise a mixed-case query",
  );
  assert.equal(
    searchName.toLowerCase(),
    "example",
    "candidate search fixture request name must be eXaMpLe",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/OrganizationPage" },
    searchFixture.page,
    "candidate search fixture page",
  );
  assert.deepEqual(
    searchFixture.page,
    exampleValues.get("OrganizationSearchMixedCase"),
    "candidate search fixture must match the OrganizationSearchMixedCase OpenAPI example",
  );
  const organizations = searchFixture.page.items;
  assert.equal(
    organizations.length,
    2,
    "candidate search example must return both matching organizations",
  );
  assert.deepEqual(
    organizations.map(({ displayName }) => displayName).sort(),
    ["Example North", "Example South"],
    "candidate search example must identify both Example North and Example South",
  );
  assert.equal(
    new Set(organizations.map(({ tenantId }) => tenantId)).size,
    2,
    "candidate search example organizations must have distinct canonical UUIDs",
  );
  for (const organization of organizations) {
    assert.equal(
      UUID.test(organization.tenantId),
      true,
      `candidate search example tenantId ${JSON.stringify(organization.tenantId)} must be a lowercase canonical UUID`,
    );
    assert.ok(
      organization.displayName.toLowerCase().includes(searchName.toLowerCase()),
      `candidate search example ${organization.displayName} must match the mixed-case query`,
    );
  }
  assert.deepEqual(
    organizations,
    [...organizations].sort(candidateCompareOrganizations),
    "candidate search example must sort case-insensitively by displayName ascending, then tenantId ascending",
  );
  assert.equal(
    searchFixture.page.nextCursor,
    null,
    "candidate search example nextCursor must be null",
  );
  const exampleNorth = organizations.find(({ displayName }) => displayName === "Example North");
  const exampleSouth = organizations.find(({ displayName }) => displayName === "Example South");
  assert.ok(exampleNorth && exampleSouth, "candidate search example defines both organizations");

  const emptyWorkspace = readCandidateFixture("example-admin-workspace-empty.json");
  assert.equal(emptyWorkspace.kind, "adminWorkspace", "admin empty workspace fixture kind");
  assert.deepEqual(
    Object.keys(emptyWorkspace).sort(),
    ["kind", "request", "response"],
    "candidate empty workspace fixture fields",
  );
  assert.deepEqual(
    emptyWorkspace.request,
    { tenantId: exampleSouth.tenantId },
    "candidate empty workspace example must target Example South",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/Workspace" },
    emptyWorkspace.response,
    "candidate empty workspace fixture response",
  );
  assert.deepEqual(
    emptyWorkspace.response,
    { organization: exampleSouth, recentOrders: [] },
    "candidate empty workspace must return Example South with an empty recent-order list",
  );
  assert.deepEqual(
    emptyWorkspace.response,
    exampleValues.get("AdminWorkspaceEmpty"),
    "candidate empty workspace fixture must match the AdminWorkspaceEmpty OpenAPI example",
  );

  const recentWorkspace = readCandidateFixture("example-admin-workspace-recent.json");
  assert.equal(recentWorkspace.kind, "adminWorkspace", "admin recent workspace fixture kind");
  assert.deepEqual(
    Object.keys(recentWorkspace).sort(),
    ["kind", "request", "response"],
    "candidate recent workspace fixture fields",
  );
  assert.deepEqual(
    recentWorkspace.request,
    { tenantId: exampleNorth.tenantId },
    "candidate recent workspace example must target Example North",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/Workspace" },
    recentWorkspace.response,
    "candidate recent workspace fixture response",
  );
  assert.deepEqual(
    recentWorkspace.response.organization,
    exampleNorth,
    "candidate recent workspace must return Example North",
  );
  assert.deepEqual(
    recentWorkspace.response,
    exampleValues.get("AdminWorkspaceRecent"),
    "candidate recent workspace fixture must match the AdminWorkspaceRecent OpenAPI example",
  );
  const recentOrders = recentWorkspace.response.recentOrders;
  assert.ok(
    Array.isArray(recentOrders) && recentOrders.length > 0 && recentOrders.length <= 10,
    "candidate recent workspace must contain 1-10 recent order summaries",
  );
  assert.equal(
    new Set(recentOrders.map(({ orderId }) => orderId)).size,
    recentOrders.length,
    "candidate workspace recent order IDs must be unique",
  );
  assert.deepEqual(
    recentOrders,
    [...recentOrders].sort(candidateCompareOrderSummaries),
    "candidate workspace recentOrders must sort createdAt DESC, orderId ASC",
  );
  assert.ok(
    recentOrders.some(({ subscriptionId }) => subscriptionId === null),
    "candidate workspace recentOrders must demonstrate the null subscriptionId state",
  );
  assert.ok(
    recentOrders.some(({ fulfillmentStatus }) => fulfillmentStatus === null),
    "candidate workspace recentOrders must demonstrate the null fulfillmentStatus state",
  );

  const lookupFixture = readCandidateFixture("example-admin-order-lookup.json");
  assert.equal(lookupFixture.kind, "adminOrderLookup", "admin lookup fixture kind");
  assert.deepEqual(
    Object.keys(lookupFixture).sort(),
    ["kind", "request", "response"],
    "candidate lookup fixture fields",
  );
  assert.equal(
    UUID.test(lookupFixture.request?.orderId ?? ""),
    true,
    "candidate lookup fixture orderId must be a lowercase canonical UUID",
  );
  assert.ok(
    recentOrders.some(({ orderId }) => orderId === lookupFixture.request.orderId),
    "candidate lookup fixture orderId must belong to Example North recent orders",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/Organization" },
    lookupFixture.response,
    "candidate lookup fixture response",
  );
  assert.deepEqual(
    lookupFixture.response,
    exampleNorth,
    "candidate lookup success must return the owning Example North organization",
  );
  assert.deepEqual(
    lookupFixture.response,
    exampleValues.get("OrderLookupOrganization"),
    "candidate lookup fixture must match the OrderLookupOrganization OpenAPI example",
  );

  const noMatchFixture = readCandidateFixture("example-admin-order-lookup-no-match.json");
  assert.equal(noMatchFixture.kind, "adminOrderLookupNoMatch", "admin no-match fixture kind");
  assert.deepEqual(
    Object.keys(noMatchFixture).sort(),
    ["cases", "kind", "response"],
    "candidate no-match fixture fields",
  );
  const knownOrderOwners = new Map(
    recentOrders.map((order) => [order.orderId, exampleNorth.tenantId]),
  );
  assert.ok(
    Array.isArray(noMatchFixture.cases) && noMatchFixture.cases.length === 2,
    "candidate no-match fixture must declare both unknown and out-of-scope cases",
  );
  assert.deepEqual(
    noMatchFixture.cases.map(({ condition }) => condition).sort(),
    ["out_of_scope", "unknown"],
    "candidate no-match cases must name unknown and out_of_scope",
  );
  const unknownNoMatchCase = noMatchFixture.cases.find(({ condition }) => condition === "unknown");
  const outOfScopeNoMatchCase = noMatchFixture.cases.find(
    ({ condition }) => condition === "out_of_scope",
  );
  assert.ok(
    unknownNoMatchCase && outOfScopeNoMatchCase,
    "candidate no-match fixture must define both unknown and out_of_scope cases",
  );
  const knownOrganizationIds = new Set(organizations.map(({ tenantId }) => tenantId));
  function assertKnownNoMatchScope(caseValue, label) {
    assert.ok(
      Array.isArray(caseValue.authorizedTenantIds) && caseValue.authorizedTenantIds.length > 0,
      `${label} authorizedTenantIds must be a non-empty array`,
    );
    assert.equal(
      new Set(caseValue.authorizedTenantIds).size,
      caseValue.authorizedTenantIds.length,
      `${label} authorizedTenantIds must be unique`,
    );
    for (const tenantId of caseValue.authorizedTenantIds) {
      assert.equal(
        UUID.test(tenantId),
        true,
        `${label} authorized tenant ID must be a lowercase canonical UUID`,
      );
      assert.ok(
        knownOrganizationIds.has(tenantId),
        `${label} authorized tenant ID must be one of the searchable fixture organizations`,
      );
    }
  }
  assert.deepEqual(
    Object.keys(unknownNoMatchCase).sort(),
    ["authorizedTenantIds", "condition", "orderId"],
    "candidate unknown no-match case fields",
  );
  assert.equal(
    UUID.test(unknownNoMatchCase.orderId),
    true,
    "candidate unknown no-match case orderId must be a lowercase canonical UUID",
  );
  assert.equal(
    knownOrderOwners.has(unknownNoMatchCase.orderId),
    false,
    "candidate unknown no-match case orderId must not be a known fixture order",
  );
  assertKnownNoMatchScope(unknownNoMatchCase, "candidate unknown no-match case");
  assert.deepEqual(
    [...unknownNoMatchCase.authorizedTenantIds].sort(),
    [exampleNorth.tenantId, exampleSouth.tenantId].sort(),
    "candidate unknown no-match case must search the full known authorized scope",
  );
  assert.deepEqual(
    Object.keys(outOfScopeNoMatchCase).sort(),
    ["authorizedTenantIds", "condition", "orderId", "ownerTenantId"],
    "candidate out_of_scope no-match case fields",
  );
  assert.equal(
    outOfScopeNoMatchCase.orderId,
    lookupFixture.request.orderId,
    "candidate out_of_scope no-match case must use the known lookup order",
  );
  assert.equal(
    outOfScopeNoMatchCase.ownerTenantId,
    exampleNorth.tenantId,
    "candidate out_of_scope no-match order owner must be Example North",
  );
  assert.equal(
    knownOrderOwners.get(outOfScopeNoMatchCase.orderId),
    outOfScopeNoMatchCase.ownerTenantId,
    "candidate out_of_scope no-match case must reference an existing known order owner",
  );
  assertKnownNoMatchScope(outOfScopeNoMatchCase, "candidate out_of_scope no-match case");
  assert.equal(
    outOfScopeNoMatchCase.authorizedTenantIds.includes(outOfScopeNoMatchCase.ownerTenantId),
    false,
    "candidate out_of_scope no-match case scope must exclude the owning Example North tenant",
  );
  assert.deepEqual(
    outOfScopeNoMatchCase.authorizedTenantIds,
    [exampleSouth.tenantId],
    "candidate out_of_scope no-match case scope must contain only Example South",
  );
  assert.notEqual(
    unknownNoMatchCase.orderId,
    outOfScopeNoMatchCase.orderId,
    "candidate no-match cases must use distinct order UUIDs",
  );
  assertMatches(
    candidate,
    { $ref: "#/components/schemas/Problem" },
    noMatchFixture.response,
    "candidate lookup no-match response",
  );
  assert.equal(noMatchFixture.response.status, 404, "candidate lookup no-match status must be 404");
  assert.equal(
    noMatchFixture.response.code,
    "not_found",
    "candidate lookup no-match code must be not_found",
  );
  assertSanitizedCandidateProblem(noMatchFixture.response, "candidate lookup no-match response");
  assert.deepEqual(
    noMatchFixture.response,
    exampleValues.get("NotFoundProblem"),
    "candidate lookup no-match response must match the NotFoundProblem OpenAPI example",
  );
  const serializedNoMatchResponse = JSON.stringify(noMatchFixture.response);
  for (const identifier of [
    unknownNoMatchCase.orderId,
    outOfScopeNoMatchCase.orderId,
    outOfScopeNoMatchCase.ownerTenantId,
    ...outOfScopeNoMatchCase.authorizedTenantIds,
  ]) {
    assert.equal(
      serializedNoMatchResponse.includes(identifier),
      false,
      "candidate lookup no-match response must not reveal order or tenant identifiers",
    );
  }
  assert.doesNotMatch(
    serializedNoMatchResponse,
    /Example North|Example South|a1b2c3d4|b2c3d4e5|orderId|tenantId/u,
    "candidate lookup no-match response must not reveal order, tenant or organization data",
  );

  function validateQueueRequest(request, label) {
    assert.ok(
      request && typeof request === "object" && !Array.isArray(request),
      `${label} request must be an object`,
    );
    const allowed = ["status", "minAgeHours", "maxAgeHours", "limit", "cursor"];
    for (const key of Object.keys(request))
      assert.ok(
        allowed.includes(key),
        `${label} request has unsupported filter ${JSON.stringify(key)}`,
      );
    if (request.status !== undefined)
      assert.ok(
        ["awaiting_approval", "paid_not_ready", "activation_failed"].includes(request.status),
        `${label} request status must be a candidate queue status; found ${JSON.stringify(request.status)}`,
      );
    for (const field of ["minAgeHours", "maxAgeHours"]) {
      if (request[field] === undefined) continue;
      assert.equal(
        Number.isInteger(request[field]),
        true,
        `${label} request ${field} must be an integer`,
      );
      assert.ok(
        request[field] >= 0 && request[field] <= 8760,
        `${label} request ${field} must be within inclusive bounds 0-8760; found ${request[field]}`,
      );
    }
    if (request.minAgeHours !== undefined && request.maxAgeHours !== undefined) {
      assert.ok(
        request.minAgeHours <= request.maxAgeHours,
        `${label} request minAgeHours must not exceed maxAgeHours`,
      );
    }
    if (request.limit !== undefined) {
      assert.equal(
        Number.isInteger(request.limit),
        true,
        `${label} request limit must be an integer`,
      );
      assert.ok(
        request.limit >= 1 && request.limit <= 100,
        `${label} request limit must be within inclusive bounds 1-100; found ${request.limit}`,
      );
    }
    if (request.cursor !== undefined) {
      assert.equal(typeof request.cursor, "string", `${label} request cursor must be a string`);
      assert.ok(
        request.cursor.length >= 1 && request.cursor.length <= 512,
        `${label} request cursor must be 1-512 characters`,
      );
    }
    return {
      status: request.status,
      minAgeHours: request.minAgeHours,
      maxAgeHours: request.maxAgeHours,
      limit: request.limit ?? 25,
      cursor: request.cursor,
    };
  }

  function validateQueuePage(fixture, label) {
    assert.equal(fixture.kind, "adminQueuePage", `${label} kind must be adminQueuePage`);
    assert.deepEqual(
      Object.keys(fixture).sort(),
      ["kind", "page", "pageClock", "request"],
      `${label} fields`,
    );
    assert.equal(typeof fixture.pageClock, "string", `${label} pageClock must be a UTC date-time`);
    assert.ok(
      fixture.pageClock.endsWith("Z") && Number.isFinite(Date.parse(fixture.pageClock)),
      `${label} pageClock must be an RFC 3339 UTC timestamp ending in Z`,
    );
    assertMatches(
      candidate,
      { $ref: "#/components/schemas/QueuePage" },
      fixture.page,
      `${label} page`,
    );
    const request = validateQueueRequest(fixture.request, label);
    const items = fixture.page?.items;
    assert.ok(Array.isArray(items), `${label} items must be an array`);
    assert.ok(
      items.length <= request.limit,
      `${label} items must not exceed request limit ${request.limit}; found ${items.length}`,
    );
    if (fixture.page.nextCursor !== null) {
      assert.equal(
        items.length,
        request.limit,
        `${label} nonterminal page must contain exactly limit ${request.limit} items`,
      );
    }
    for (const [index, row] of items.entries()) {
      const rowLabel = `${label}.items[${index}]`;
      assertMatches(candidate, { $ref: "#/components/schemas/QueueRow" }, row, rowLabel);
      assert.ok(
        organizations.some(
          (organization) => JSON.stringify(organization) === JSON.stringify(row.organization),
        ),
        `${rowLabel} organization must be one of the searchable authorized organizations`,
      );
      const age = candidateWholeHoursSince(row.order.createdAt, fixture.pageClock);
      assert.ok(age >= 0, `${rowLabel} createdAt must not be after pageClock`);
      if (request.status !== undefined) {
        assert.equal(
          row.queueStatus,
          request.status,
          `${rowLabel} queueStatus ${JSON.stringify(row.queueStatus)} must match request status ${JSON.stringify(request.status)}`,
        );
      }
      if (request.minAgeHours !== undefined) {
        assert.ok(
          age >= request.minAgeHours,
          `${rowLabel} age ${age}h is below minAgeHours ${request.minAgeHours}`,
        );
      }
      if (request.maxAgeHours !== undefined) {
        assert.ok(
          age <= request.maxAgeHours,
          `${rowLabel} age ${age}h is above maxAgeHours ${request.maxAgeHours}`,
        );
      }
      if (row.order.status === "pendingApproval") {
        assert.equal(
          row.queueStatus,
          "awaiting_approval",
          `${rowLabel} pendingApproval must map to awaiting_approval; found ${JSON.stringify(row.queueStatus)}`,
        );
        assert.notEqual(
          row.order.fulfillmentStatus,
          "failed",
          `${rowLabel} awaiting approval cannot carry terminal failure`,
        );
      } else if (row.order.status === "pendingReadiness") {
        assert.equal(
          row.queueStatus,
          "paid_not_ready",
          `${rowLabel} pendingReadiness must map to paid_not_ready; found ${JSON.stringify(row.queueStatus)}`,
        );
        assert.notEqual(
          row.order.fulfillmentStatus,
          "failed",
          `${rowLabel} retryable readiness must never appear as terminal failure`,
        );
        assert.ok(
          ["awaitingEvidence", "verifying", "ready"].includes(row.order.fulfillmentStatus),
          `${rowLabel} paid_not_ready must keep a nonterminal fulfillment status`,
        );
      } else if (row.order.status === "failed") {
        assert.equal(
          row.queueStatus,
          "activation_failed",
          `${rowLabel} failed order must map to activation_failed; found ${JSON.stringify(row.queueStatus)}`,
        );
        assert.equal(
          row.order.fulfillmentStatus,
          "failed",
          `${rowLabel} activation_failed must have terminal fulfillment status failed; found ${JSON.stringify(row.order.fulfillmentStatus)}`,
        );
      } else {
        assert.fail(
          `${rowLabel} order status ${JSON.stringify(row.order.status)} is not queue-eligible; only pendingApproval, pendingReadiness and failed are allowed`,
        );
      }
    }
    for (let index = 1; index < items.length; index++) {
      assert.ok(
        candidateCompareOrderSummaries(items[index - 1].order, items[index].order) < 0,
        `${label} items must sort createdAt DESC, orderId ASC`,
      );
    }
    return { fixture, request, items };
  }

  const queueFirst = validateQueuePage(
    readCandidateFixture("example-admin-work-queue-first.json"),
    "candidate queue first page",
  );
  const queueNext = validateQueuePage(
    readCandidateFixture("example-admin-work-queue-next.json"),
    "candidate queue next page",
  );
  const queueOutcomes = validateQueuePage(
    readCandidateFixture("example-admin-work-queue-outcomes.json"),
    "candidate queue outcomes",
  );
  assert.deepEqual(
    queueFirst.fixture.page,
    exampleValues.get("AdminWorkQueueFirstPage"),
    "candidate queue first fixture must match the AdminWorkQueueFirstPage OpenAPI example",
  );
  assert.deepEqual(
    queueNext.fixture.page,
    exampleValues.get("AdminWorkQueueNextPage"),
    "candidate queue next fixture must match the AdminWorkQueueNextPage OpenAPI example",
  );
  assert.deepEqual(
    queueOutcomes.fixture.page,
    exampleValues.get("AdminWorkQueueOutcomes"),
    "candidate queue outcomes fixture must match the AdminWorkQueueOutcomes OpenAPI example",
  );

  const outcomeStatuses = queueOutcomes.items.map(({ queueStatus }) => queueStatus);
  for (const queueStatus of ["awaiting_approval", "paid_not_ready", "activation_failed"]) {
    assert.ok(
      outcomeStatuses.includes(queueStatus),
      `candidate queue outcomes must include ${queueStatus}`,
    );
  }
  assert.ok(
    queueOutcomes.items.some(
      ({ queueStatus, order }) =>
        queueStatus === "paid_not_ready" && order.fulfillmentStatus === "verifying",
    ),
    "candidate queue outcomes must show retryable paid_not_ready with verifying fulfillment",
  );
  assert.ok(
    queueOutcomes.items.some(
      ({ queueStatus, order }) =>
        queueStatus === "activation_failed" && order.fulfillmentStatus === "failed",
    ),
    "candidate queue outcomes must show terminal activation_failed with failed fulfillment",
  );
  assert.equal(
    queueOutcomes.fixture.page.nextCursor,
    null,
    "candidate queue outcomes final page nextCursor must be null",
  );

  assert.equal(
    queueFirst.fixture.request.status,
    "paid_not_ready",
    "candidate queue first page request status must be paid_not_ready",
  );
  assert.equal(
    queueFirst.fixture.request.minAgeHours,
    24,
    "candidate queue first page request minAgeHours must be 24",
  );
  assert.equal(
    queueFirst.fixture.request.maxAgeHours,
    undefined,
    "candidate queue first page request must omit maxAgeHours to prove omitted bounds do not limit age",
  );
  assert.equal(
    queueFirst.fixture.request.limit,
    1,
    "candidate queue first page request limit must be 1",
  );
  assert.equal(
    queueFirst.fixture.request.cursor,
    undefined,
    "candidate queue first page request must not carry a cursor",
  );
  assert.equal(
    typeof queueFirst.fixture.page.nextCursor,
    "string",
    "candidate queue first page must return a cursor because another match exists",
  );
  assert.equal(
    queueNext.fixture.pageClock,
    queueFirst.fixture.pageClock,
    "candidate queue continuation must keep the first-page clock",
  );
  assert.equal(
    queueNext.fixture.request.cursor,
    queueFirst.fixture.page.nextCursor,
    "candidate queue continuation cursor must equal first-page nextCursor",
  );
  for (const key of ["status", "minAgeHours", "maxAgeHours", "limit"]) {
    assert.deepEqual(
      queueNext.fixture.request[key],
      queueFirst.fixture.request[key],
      `candidate queue continuation must keep request ${key}`,
    );
  }
  assert.equal(
    queueNext.fixture.page.nextCursor,
    null,
    "candidate queue final page nextCursor must be null",
  );
  const eligible = queueOutcomes.items
    .filter((row) => {
      if (queueFirst.request.status !== undefined && row.queueStatus !== queueFirst.request.status)
        return false;
      const age = candidateWholeHoursSince(row.order.createdAt, queueFirst.fixture.pageClock);
      if (queueFirst.request.minAgeHours !== undefined && age < queueFirst.request.minAgeHours)
        return false;
      if (queueFirst.request.maxAgeHours !== undefined && age > queueFirst.request.maxAgeHours)
        return false;
      return true;
    })
    .sort((left, right) => candidateCompareOrderSummaries(left.order, right.order));
  assert.ok(
    eligible.length > queueFirst.request.limit,
    "candidate queue continuation proof requires more eligible rows than the page limit",
  );
  const firstPage = eligible.slice(0, queueFirst.request.limit);
  const nextPage = eligible.slice(queueFirst.request.limit, queueFirst.request.limit * 2);
  assert.deepEqual(
    queueFirst.items,
    firstPage,
    "candidate queue first page must equal the first eligible slice in deterministic order",
  );
  assert.deepEqual(
    queueNext.items,
    nextPage,
    "candidate queue next page must continue with the next eligible slice without repeat or omission",
  );
  assert.deepEqual(
    [...queueFirst.items, ...queueNext.items],
    eligible,
    "candidate queue pages must cover every eligible row exactly once in deterministic order",
  );

  const problemsFixture = readCandidateFixture("example-problems.json");
  assert.equal(problemsFixture.kind, "problemCatalog", "problem catalog fixture kind");
  assert.deepEqual(
    Object.keys(problemsFixture).sort(),
    ["examples", "kind"],
    "problem catalog fixture fields",
  );
  assert.ok(Array.isArray(problemsFixture.examples), "problem catalog examples must be an array");
  assert.equal(
    problemsFixture.examples.length,
    PROBLEM_CODES.size,
    "problem catalog must contain every frozen failure class",
  );
  const catalogByCode = new Map();
  for (const problem of problemsFixture.examples) {
    assertMatches(
      candidate,
      { $ref: "#/components/schemas/Problem" },
      problem,
      "problem catalog example",
    );
    assert.equal(
      PROBLEM_CODES.get(problem.code),
      problem.status,
      `problem catalog ${problem.code} status must match its frozen status mapping`,
    );
    for (const key of Object.keys(problem)) {
      assert.ok(
        CANDIDATE_PROBLEM_ALLOWED_FIELDS.includes(key),
        `problem catalog ${problem.code} must not include unexpected Problem extension field ${JSON.stringify(key)}`,
      );
    }
    catalogByCode.set(problem.code, problem);
  }
  for (const [exampleName, status, code] of CANDIDATE_ADMIN_WORKSPACE_PROBLEMS) {
    const example = exampleValues.get(exampleName);
    assert.ok(example, `admin example ${exampleName} must exist`);
    assert.equal(example.code, code, `admin example ${exampleName} code must be ${code}`);
    assert.equal(example.status, status, `admin example ${exampleName} status must be ${status}`);
    assert.equal(
      PROBLEM_CODES.get(example.code),
      example.status,
      `admin example ${exampleName} status must match its frozen code mapping`,
    );
    assertSanitizedCandidateProblem(example, `admin example ${exampleName}`);
    assert.ok(catalogByCode.has(code), `problem catalog must contain the ${code} failure class`);
  }

  for (const expected of CANDIDATE_ADMIN_WORKSPACE_OPERATIONS) {
    const operation = candidate.paths?.[expected.path]?.[expected.method];
    for (const [slot, exampleName] of Object.entries(expected.successExamples)) {
      assertCommerceSuccessBody(
        candidate,
        operation,
        200,
        "application/json",
        exampleValues.get(exampleName),
        `candidate ${expected.operationId} 200 example ${slot} (${exampleName})`,
      );
    }
  }

  return {
    operations: candidateOperations.length,
    schemas: CANDIDATE_ADMIN_WORKSPACE_SCHEMAS.length,
    examples: Object.keys(CANDIDATE_ADMIN_WORKSPACE_EXAMPLE_SCHEMAS).length,
    fixtures: ADMIN_WORKSPACE_FIXTURES.length,
    errors: CANDIDATE_ADMIN_WORKSPACE_PROBLEMS.length,
  };
}
