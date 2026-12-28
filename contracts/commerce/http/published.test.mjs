import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import fs from "node:fs";
import test from "node:test";
import Ajv2020 from "ajv/dist/2020.js";
import addFormats from "ajv-formats";
import { parse } from "yaml";

const escapeDescriptionPointerSegment = (segment) =>
  String(segment).replaceAll("~", "~0").replaceAll("/", "~1");
const descriptionPointer = (...segments) =>
  segments.map((segment) => `/${escapeDescriptionPointerSegment(segment)}`).join("");
const appendDescriptionPointer = (pointer, segment) =>
  `${pointer}/${escapeDescriptionPointerSegment(segment)}`;
const APPROVED_DESCRIPTION_POINTERS = new Map([
  [
    "customer.openapi.yaml",
    new Set([
      descriptionPointer("info", "description"),
      descriptionPointer("components", "securitySchemes", "bearerAuth", "description"),
      descriptionPointer("paths", "/v1/commerce/orders", "post", "description"),
      descriptionPointer("paths", "/v1/commerce/orders/{orderId}", "get", "description"),
      descriptionPointer("x-commerce-error-wire", "description"),
      descriptionPointer("x-commerce-error-wire", "licensingNotFound", "description"),
      descriptionPointer("x-commerce-error-wire", "licensingConfirmation", "description"),
    ]),
  ],
  [
    "admin.openapi.yaml",
    new Set([
      descriptionPointer("info", "description"),
      descriptionPointer("components", "securitySchemes", "bearerAuth", "description"),
      descriptionPointer(
        "paths",
        "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision",
        "post",
        "description",
      ),
      descriptionPointer(
        "paths",
        "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence",
        "post",
        "description",
      ),
    ]),
  ],
]);
const CUSTOMER_STRUCTURE_SHA256 =
  "6310e71a8da99e961126402ae43f45f5b524b44e2ece137255b7ae17244b9395";
const ADMIN_STRUCTURE_SHA256 = "79b424de8c7b29d50a5dda88f4430fd0e82b8db20e0fcb6c7669b10f48d94675";
const FROZEN_OPENAPI_STRUCTURE_DIGESTS = new Map([
  ["customer.openapi.yaml", CUSTOMER_STRUCTURE_SHA256],
  ["admin.openapi.yaml", ADMIN_STRUCTURE_SHA256],
]);
const SAFE_INTEGER = 9007199254740991;
const FROZEN_PUBLIC_SERVERS = [{ url: "https://api.teck.cloud" }];
const HTTP_METHODS = ["get", "put", "post", "delete", "patch", "head", "options", "trace"];
const STAGED_ADMIN_CATALOG_FILE = "proposed-admin-catalog.openapi.yaml";
const STAGED_ADMIN_CATALOG_PATH = "/v1/admin/commerce/tenants/{tenantId}/catalog";
const STAGED_ADMIN_CATALOG_STRUCTURE_SHA256 =
  "d54372ecbed43cb5d11aa80d6fd48c49787acdebea330cf7de00ce3338696cee";
const PRODUCT_FAMILY_PATTERN = "^[a-z][a-z0-9-]{0,63}$";

const ACTIVE_DOCUMENTS = new Map(
  ["customer.openapi.yaml", "admin.openapi.yaml"].map((file) => [
    file,
    parse(fs.readFileSync(new URL(`v1/${file}`, import.meta.url), "utf8")),
  ]),
);

function canonicalStructure(value, approved, pointer = "") {
  if (Array.isArray(value))
    return value.map((item, index) => canonicalStructure(item, approved, `${pointer}/${index}`));
  if (value && typeof value === "object") {
    // A null prototype keeps every parsed member an own data property. A plain
    // object literal would route a member named `__proto__` through the
    // inherited setter, silently dropping it from the projection instead of
    // freezing it.
    const projected = Object.create(null);
    for (const key of Object.keys(value).sort()) {
      const next = appendDescriptionPointer(pointer, key);
      if (approved.has(next)) {
        assert.equal(typeof value[key], "string", next);
        assert.ok(value[key].trim(), next);
        approved.delete(next);
        continue;
      }
      projected[key] = canonicalStructure(value[key], approved, next);
    }
    return projected;
  }
  return value;
}

function structure(document, file) {
  const remaining = new Set(APPROVED_DESCRIPTION_POINTERS.get(file));
  const projected = canonicalStructure(document, remaining);
  assert.deepEqual([...remaining], [], "Missing editable descriptions");
  return createHash("sha256").update(JSON.stringify(projected)).digest("hex");
}

function stagedStructure(document) {
  return createHash("sha256")
    .update(JSON.stringify(canonicalStructure(document, new Set())))
    .digest("hex");
}

function pointerValue(document, pointer) {
  if (pointer === "#") return document;
  let current = document;
  for (const raw of pointer.slice(2).split("/")) {
    const segment = raw.replaceAll("~1", "/").replaceAll("~0", "~");
    if (!current || typeof current !== "object" || !Object.hasOwn(current, segment))
      return undefined;
    current = current[segment];
  }
  return current;
}

function collectDocumentAnchors(value, anchors = new Set()) {
  if (Array.isArray(value)) {
    for (const child of value) collectDocumentAnchors(child, anchors);
    return anchors;
  }
  if (!value || typeof value !== "object") return anchors;
  for (const [key, child] of Object.entries(value)) {
    if ((key === "$anchor" || key === "$dynamicAnchor") && typeof child === "string")
      anchors.add(child);
    collectDocumentAnchors(child, anchors);
  }
  return anchors;
}

function operationsOf(document, label = "OpenAPI") {
  const operations = [];
  for (const [route, pathItem] of Object.entries(document.paths ?? {})) {
    if (!pathItem || typeof pathItem !== "object" || Array.isArray(pathItem)) continue;
    assert.equal(
      Object.hasOwn(pathItem, "$ref"),
      false,
      `${label} path ${route} must be an inline Path Item`,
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

function assertNoWebhooks(document, label) {
  assert.equal(
    Object.hasOwn(document, "webhooks"),
    false,
    `${label} OpenAPI must not declare webhooks`,
  );
  assert.equal(
    Object.hasOwn(document.components ?? {}, "callbacks"),
    false,
    `${label} OpenAPI components must not declare callbacks`,
  );
}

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
      `${label} ${pointer} reference ${JSON.stringify(reference)} must resolve inside the validated document`,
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
      `${label} ${pointer} reference ${JSON.stringify(reference)} has no $anchor or $dynamicAnchor named ${anchor}`,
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
        assert.fail(`${label} ${childPointer} declares $id, which changes the base URI`);
      if (key === "$ref" || key === "$dynamicRef") assertReference(value, childPointer);
      visit(value, childPointer);
    }
  };
  visit(document, "$");
}

function assertFrozenEdgeOrigin(document, label) {
  assert.deepEqual(
    document.servers,
    FROZEN_PUBLIC_SERVERS,
    `${label} document-level servers must be exactly ${JSON.stringify(FROZEN_PUBLIC_SERVERS)}`,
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
        `${operationLabel} effective servers must be exactly ${JSON.stringify(FROZEN_PUBLIC_SERVERS)}`,
      );
      assert.equal(
        Object.hasOwn(operation, "servers"),
        false,
        `${operationLabel} must not declare an operation-level server override`,
      );
    }
    if (Object.hasOwn(pathItem, "servers")) {
      assert.fail(
        `${label} path ${route} must not declare a path-level servers override for ${operations
          .map(([, { operationId }]) => operationId)
          .join(", ")}`,
      );
    }
  }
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
    `${label} components.securitySchemes.bearerAuth must declare ${JSON.stringify(expected)}`,
  );
  if (Object.hasOwn(bearerAuth, "description"))
    assert.equal(
      typeof description,
      "string",
      `${label} components.securitySchemes.bearerAuth description must be a string`,
    );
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
    assert.equal(typeof reference, "string", `${label} response $ref must be a string`);
    assert.match(reference, /^#\//u, `${label} response $ref must resolve locally`);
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
    `${label} must be a Response Object`,
  );
  return current;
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
    assert.equal(typeof reference, "string", `${label} example $ref must be a string`);
    assert.match(reference, /^#\//u, `${label} example $ref must resolve locally`);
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
    `${label} must be an Example Object`,
  );
  assert.equal(
    Object.hasOwn(current, "externalValue"),
    false,
    `${label} must not use externalValue; examples must be inline`,
  );
  assert.ok(Object.hasOwn(current, "value"), `${label} must mount an inline example value`);
  return current.value;
}

const ajv = addFormats(new Ajv2020({ strictSchema: false, ownProperties: true }));

function assertExampleMatches(document, schema, value, label) {
  const valid = ajv.compile({
    components: { schemas: document.components.schemas },
    ...schema,
  });
  assert.ok(valid(value), `${label}: ${ajv.errorsText(valid.errors, { dataVar: "$" })}`);
}

function validateStagedAdminCatalog(stagedOpenApi, customer, admin) {
  const label = "proposed admin catalog amendment";
  assert.equal(stagedOpenApi.openapi, "3.1.0", `${label} must use OpenAPI 3.1.0`);
  assert.equal(stagedOpenApi.info?.version, "1.0.0", `${label} must be versioned 1.0.0`);
  assert.equal(
    stagedOpenApi.info?.title,
    "Proposed Commerce admin catalog amendment",
    `${label} title`,
  );
  assertNoWebhooks(stagedOpenApi, label);
  assertLocalReferenceBoundary(stagedOpenApi, label);
  assertFrozenEdgeOrigin(stagedOpenApi, label);
  assertBearerAuthScheme(stagedOpenApi, label);
  assert.deepEqual(
    stagedOpenApi.security,
    [{ bearerAuth: [] }],
    `${label} must require bearerAuth`,
  );
  const metadata = stagedOpenApi["x-commerce-amendment"];
  assert.ok(
    metadata && typeof metadata === "object" && !Array.isArray(metadata),
    `${label} must declare x-commerce-amendment metadata`,
  );
  assert.deepEqual(
    Object.keys(metadata).sort(),
    ["activation", "documentationScope", "status", "targetDocument"],
    `${label} x-commerce-amendment must declare exactly its four fields`,
  );
  assert.equal(metadata.status, "proposed", `${label} status must be proposed`);
  assert.equal(metadata.activation, "PF-2", `${label} activation must be PF-2`);
  assert.equal(
    metadata.targetDocument,
    "admin.openapi.yaml",
    `${label} targetDocument must be admin.openapi.yaml`,
  );
  assert.equal(
    metadata.documentationScope,
    "loopback",
    `${label} documentation scope must be loopback`,
  );
  assert.deepEqual(
    Object.keys(stagedOpenApi.paths ?? {}),
    [STAGED_ADMIN_CATALOG_PATH],
    `${label} must declare exactly the tenant catalog path`,
  );
  const pathItem = stagedOpenApi.paths[STAGED_ADMIN_CATALOG_PATH];
  assert.ok(
    pathItem && typeof pathItem === "object" && !Array.isArray(pathItem),
    `${label} catalog path must be a path item object`,
  );
  assert.deepEqual(
    Object.keys(pathItem).sort(),
    ["get"],
    `${label} catalog path must expose only GET`,
  );
  const operation = pathItem.get;
  assert.equal(
    operation.operationId,
    "getAdminCommerceCatalog",
    `${label} operationId must be getAdminCommerceCatalog`,
  );
  assert.equal(
    operation["x-required-permission"],
    "CommerceOrdersRead",
    `${label} permission must be CommerceOrdersRead`,
  );
  assert.deepEqual(operation.tags, ["Admin catalog"], `${label} tag must be Admin catalog`);
  assert.equal(Object.hasOwn(operation, "requestBody"), false, `${label} has no request body`);
  assert.equal(Object.hasOwn(operation, "callbacks"), false, `${label} has no callbacks`);
  assert.equal(
    Object.hasOwn(operation, "security"),
    false,
    `${label} inherits document bearerAuth`,
  );
  assert.deepEqual(
    operation.parameters,
    [{ $ref: "#/components/parameters/TenantId" }],
    `${label} must require only the TenantId path parameter`,
  );
  const tenantParameter = stagedOpenApi.components?.parameters?.TenantId;
  assert.equal(tenantParameter?.name, "tenantId", `${label} TenantId parameter name`);
  assert.equal(tenantParameter?.in, "path", `${label} TenantId parameter in path`);
  assert.equal(tenantParameter?.required, true, `${label} TenantId parameter must be required`);
  assert.equal(
    tenantParameter?.schema?.$ref,
    "#/components/schemas/TenantId",
    `${label} TenantId parameter schema must reference TenantId`,
  );
  const tenantSchema = stagedOpenApi.components?.schemas?.TenantId;
  assert.equal(tenantSchema?.type, "string", `${label} TenantId must be a string`);
  assert.equal(tenantSchema?.format, "uuid", `${label} TenantId must use uuid format`);
  assert.equal(
    tenantSchema?.pattern,
    "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
    `${label} TenantId must preserve the lowercase UUID shape`,
  );
  assert.equal(
    Object.hasOwn(tenantSchema ?? {}, "enum"),
    false,
    `${label} TenantId must remain an unrestricted lowercase UUID, not an enum of particular UUIDs`,
  );
  assert.equal(
    Object.hasOwn(tenantSchema ?? {}, "const"),
    false,
    `${label} TenantId must remain an unrestricted lowercase UUID, not a single const value`,
  );
  assert.deepEqual(
    Object.keys(operation.responses ?? {}).sort(),
    ["200", "400", "401", "403", "503"],
    `${label} must declare exactly 200, 400, 401, 403 and 503 responses`,
  );
  const success = resolveResponseObject(stagedOpenApi, operation.responses["200"], `${label} 200`);
  assert.deepEqual(
    Object.keys(success.content ?? {}),
    ["application/json"],
    `${label} 200 must use only application/json`,
  );
  const successMedia = success.content["application/json"];
  assert.equal(
    successMedia?.schema?.$ref,
    "#/components/schemas/CatalogResponse",
    `${label} 200 schema must reference CatalogResponse`,
  );
  assert.equal(
    successMedia?.examples?.catalog?.$ref,
    "#/components/examples/AdminCatalog",
    `${label} 200 example must reference AdminCatalog`,
  );
  const schemas = stagedOpenApi.components?.schemas;
  assert.ok(schemas && typeof schemas === "object", `${label} must define components.schemas`);
  assert.deepEqual(
    schemas.Problem,
    admin.components.schemas.Problem,
    `${label} Problem schema must match the active Admin Problem schema`,
  );
  const errorResponses = new Map([
    ["400", ["invalid_request", "ValidationProblem"]],
    ["401", ["unauthenticated", "Unauthenticated"]],
    ["403", ["forbidden", "Forbidden"]],
    ["503", ["dependency_unavailable", "Unavailable"]],
  ]);
  for (const [status, [code, responseName]] of errorResponses) {
    const declared = operation.responses[status];
    assert.equal(
      declared?.$ref,
      `#/components/responses/${responseName}`,
      `${label} ${status} response must reference ${responseName}`,
    );
    const response = resolveResponseObject(stagedOpenApi, declared, `${label} ${status}`);
    assert.deepEqual(
      Object.keys(response.content ?? {}),
      ["application/problem+json"],
      `${label} ${status} response must use only application/problem+json`,
    );
    const media = response.content["application/problem+json"];
    assert.equal(
      media?.schema?.$ref,
      "#/components/schemas/Problem",
      `${label} ${status} response schema must reference Problem`,
    );
    const exampleSlots = Object.entries(media?.examples ?? {});
    assert.ok(exampleSlots.length > 0, `${label} ${status} response must include an example`);
    const codes = new Set();
    for (const [slot, example] of exampleSlots) {
      const exampleLabel = `${label} ${status} example ${slot}`;
      const value = resolveExampleValue(stagedOpenApi, example, exampleLabel);
      assertExampleMatches(stagedOpenApi, media?.schema, value, exampleLabel);
      assert.equal(value.status, Number(status), `${exampleLabel} status must match ${status}`);
      assert.equal(value.code, code, `${exampleLabel} code must be ${code}`);
      codes.add(value.code);
    }
    assert.deepEqual([...codes], [code], `${label} ${status} response must advertise only ${code}`);
  }
  assert.ok(
    Object.hasOwn(stagedOpenApi.components?.responses?.Unavailable?.headers ?? {}, "Retry-After"),
    `${label} 503 response must keep the Retry-After header`,
  );
  assert.equal(schemas.Money?.type, "object", `${label} Money schema`);
  assert.deepEqual(
    schemas.Money?.required,
    ["amountMinor", "currency"],
    `${label} Money required fields`,
  );
  assert.equal(schemas.Money?.properties?.amountMinor?.type, "integer", `${label} amountMinor`);
  assert.equal(schemas.Money?.properties?.amountMinor?.minimum, 1, `${label} amountMinor min`);
  assert.equal(
    schemas.Money?.properties?.amountMinor?.maximum,
    SAFE_INTEGER,
    `${label} amountMinor max`,
  );
  assert.equal(schemas.Money?.properties?.currency?.pattern, "^[A-Z]{3}$", `${label} currency`);
  assert.equal(schemas.Money?.additionalProperties, false, `${label} Money additionalProperties`);
  assert.deepEqual(schemas.Tier?.enum, ["shared", "dedicated"], `${label} Tier enum`);
  assert.equal(
    schemas.AddOnCode?.pattern,
    "^[A-Za-z][A-Za-z0-9_-]{0,63}$",
    `${label} AddOnCode pattern`,
  );
  assert.equal(schemas.ProductFamilyId?.type, "string", `${label} ProductFamilyId type`);
  assert.equal(
    schemas.ProductFamilyId?.pattern,
    PRODUCT_FAMILY_PATTERN,
    `${label} ProductFamilyId pattern`,
  );
  assert.equal(
    Object.hasOwn(schemas.ProductFamilyId ?? {}, "enum"),
    false,
    `${label} ProductFamilyId must not be an enum`,
  );
  assert.equal(
    Object.hasOwn(schemas.ProductFamilyId ?? {}, "const"),
    false,
    `${label} ProductFamilyId must remain extensible, not be restricted by const`,
  );
  assert.deepEqual(
    schemas.CatalogResponse?.required,
    ["offers"],
    `${label} CatalogResponse required fields`,
  );
  const offersProperty = schemas.CatalogResponse?.properties?.offers;
  assert.equal(offersProperty?.type, "array", `${label} offers must be an array`);
  assert.equal(offersProperty?.minItems, 1, `${label} offers minItems`);
  assert.equal(offersProperty?.maxItems, 20, `${label} offers maxItems`);
  assert.equal(
    offersProperty?.items?.$ref,
    "#/components/schemas/Offer",
    `${label} offers must reference Offer`,
  );
  assert.equal(
    schemas.CatalogResponse?.additionalProperties,
    true,
    `${label} CatalogResponse must allow additive fields`,
  );
  assert.deepEqual(
    schemas.Offer?.required,
    ["offerId", "productFamilyId", "tier", "displayName", "basePrice", "addOns"],
    `${label} Offer must require productFamilyId`,
  );
  assert.equal(schemas.Offer?.properties?.offerId?.type, "string", `${label} Offer offerId`);
  assert.equal(schemas.Offer?.properties?.offerId?.minLength, 1, `${label} Offer offerId min`);
  assert.equal(schemas.Offer?.properties?.offerId?.maxLength, 64, `${label} Offer offerId max`);
  assert.equal(
    schemas.Offer?.properties?.productFamilyId?.$ref,
    "#/components/schemas/ProductFamilyId",
    `${label} Offer productFamilyId reference`,
  );
  assert.equal(
    schemas.Offer?.properties?.tier?.$ref,
    "#/components/schemas/Tier",
    `${label} Offer tier reference`,
  );
  assert.equal(
    schemas.Offer?.properties?.displayName?.minLength,
    1,
    `${label} Offer displayName min`,
  );
  assert.equal(
    schemas.Offer?.properties?.displayName?.maxLength,
    120,
    `${label} Offer displayName max`,
  );
  assert.equal(
    schemas.Offer?.properties?.basePrice?.$ref,
    "#/components/schemas/Money",
    `${label} Offer basePrice reference`,
  );
  assert.equal(schemas.Offer?.properties?.addOns?.type, "array", `${label} Offer addOns`);
  assert.equal(schemas.Offer?.properties?.addOns?.maxItems, 20, `${label} Offer addOns max`);
  assert.equal(
    schemas.Offer?.properties?.addOns?.items?.$ref,
    "#/components/schemas/AddOn",
    `${label} Offer addOns item reference`,
  );
  assert.equal(schemas.Offer?.additionalProperties, true, `${label} Offer additionalProperties`);
  assert.deepEqual(
    schemas.AddOn?.required,
    ["code", "productFamilyId", "displayName", "price"],
    `${label} AddOn must require productFamilyId`,
  );
  assert.equal(
    schemas.AddOn?.properties?.code?.$ref,
    "#/components/schemas/AddOnCode",
    `${label} AddOn code reference`,
  );
  assert.equal(
    schemas.AddOn?.properties?.productFamilyId?.$ref,
    "#/components/schemas/ProductFamilyId",
    `${label} AddOn productFamilyId reference`,
  );
  assert.equal(
    schemas.AddOn?.properties?.displayName?.maxLength,
    120,
    `${label} AddOn displayName max`,
  );
  assert.equal(
    schemas.AddOn?.properties?.price?.$ref,
    "#/components/schemas/Money",
    `${label} AddOn price reference`,
  );
  assert.equal(schemas.AddOn?.additionalProperties, true, `${label} AddOn additionalProperties`);
  const adminCatalogExample = resolveExampleValue(
    stagedOpenApi,
    stagedOpenApi.components?.examples?.AdminCatalog,
    `${label} AdminCatalog example`,
  );
  assert.ok(
    Array.isArray(adminCatalogExample.offers) && adminCatalogExample.offers.length > 0,
    `${label} AdminCatalog example must include offers`,
  );
  for (const [index, offer] of adminCatalogExample.offers.entries()) {
    assert.ok(
      typeof offer.productFamilyId === "string",
      `${label} AdminCatalog example: $.offers[${index}].productFamilyId is required`,
    );
    assert.match(
      offer.productFamilyId,
      new RegExp(PRODUCT_FAMILY_PATTERN, "u"),
      `${label} AdminCatalog example: $.offers[${index}].productFamilyId`,
    );
    for (const addOn of offer.addOns ?? [])
      assert.equal(
        addOn.productFamilyId,
        offer.productFamilyId,
        `${label} AdminCatalog example add-on ${addOn.code} must inherit its offer family`,
      );
  }
  assertExampleMatches(
    stagedOpenApi,
    successMedia?.schema,
    adminCatalogExample,
    `${label} AdminCatalog example`,
  );
  assert.deepEqual(
    adminCatalogExample,
    customer.components.examples.Catalog.value,
    `${label} AdminCatalog example must match the customer catalog example with families`,
  );
  for (const [name, document] of [
    ["customer", customer],
    ["admin", admin],
  ]) {
    assert.equal(
      Object.hasOwn(document.paths ?? {}, STAGED_ADMIN_CATALOG_PATH),
      false,
      `${label}: active ${name} OpenAPI must not mount the staged catalog path before PF-2`,
    );
    assert.equal(
      operationsOf(document, name).some(
        ({ operation: activeOperation }) =>
          activeOperation.operationId === "getAdminCommerceCatalog",
      ),
      false,
      `${label}: active ${name} OpenAPI must not expose getAdminCommerceCatalog before PF-2`,
    );
  }
  const digest = stagedStructure(stagedOpenApi);
  assert.equal(
    digest,
    STAGED_ADMIN_CATALOG_STRUCTURE_SHA256,
    `${label} structural digest ${digest} must equal the agreed staged OpenAPI structure ${STAGED_ADMIN_CATALOG_STRUCTURE_SHA256}; any unapproved change to the staged wire shape is structural drift`,
  );
}

function assertInlineProductFamilyId(schema, label) {
  const field = schema?.properties?.productFamilyId;
  assert.ok(field, `${label} must declare productFamilyId`);
  assert.equal(field.type, "string", `${label} productFamilyId must be a string`);
  assert.equal(
    field.pattern,
    PRODUCT_FAMILY_PATTERN,
    `${label} productFamilyId must match ${PRODUCT_FAMILY_PATTERN}`,
  );
  assert.equal(
    Object.hasOwn(field, "enum"),
    false,
    `${label} productFamilyId must stay opaque and extensible, not an enum`,
  );
  assert.equal(
    Object.hasOwn(field, "nullable"),
    false,
    `${label} productFamilyId must be absent rather than nullable`,
  );
  assert.equal(
    schema.required.includes("productFamilyId"),
    false,
    `${label} productFamilyId must stay optional`,
  );
}

function assertOptionalOrderIdentity(schema, label) {
  const offerId = schema?.properties?.offerId;
  assert.ok(offerId, `${label} must declare offerId`);
  assert.equal(offerId.type, "string", `${label} offerId must be a string`);
  assert.equal(offerId.minLength, 1, `${label} offerId must be nonempty`);
  assert.equal(offerId.maxLength, 64, `${label} offerId must keep the catalog offer ID bound`);
  assert.equal(schema.required.includes("offerId"), false, `${label} offerId must stay optional`);
  assertInlineProductFamilyId(schema, label);
}

const stagedDocument = parse(
  fs.readFileSync(new URL(`v1/${STAGED_ADMIN_CATALOG_FILE}`, import.meta.url), "utf8"),
);

for (const [file, expected] of FROZEN_OPENAPI_STRUCTURE_DIGESTS) {
  const document = ACTIVE_DOCUMENTS.get(file);
  test(`${file} keeps its published v1 structure, examples and access rules`, () => {
    assert.equal(structure(document, file), expected);
  });
  test(`${file} permits edits only to approved prose`, () => {
    const changed = structuredClone(document);
    changed.info.description = "Revised API guidance";
    assert.equal(structure(changed, file), expected);
    for (const override of [
      { security: [] },
      { servers: [{ url: "https://other.invalid" }] },
      { paths: { ...changed.paths, "/new": {} } },
      { webhooks: {} },
      {
        components: {
          ...changed.components,
          schemas: { other: { $ref: "https://other.invalid/schema" } },
        },
      },
      { ["__proto__"]: { extra: true } },
    ]) {
      assert.notEqual(structure({ ...changed, ...override }, file), expected);
    }
    delete changed.info.description;
    assert.throws(() => structure(changed, file), /Missing editable descriptions/);
  });
}

test("product-family response additions stay optional, bounded and extensible", () => {
  const customerSchemas = ACTIVE_DOCUMENTS.get("customer.openapi.yaml").components.schemas;
  const adminSchemas = ACTIVE_DOCUMENTS.get("admin.openapi.yaml").components.schemas;
  assert.deepEqual(
    customerSchemas.Offer.required,
    ["offerId", "tier", "displayName", "basePrice", "addOns"],
    "customer Offer keeps its required fields",
  );
  assertInlineProductFamilyId(customerSchemas.Offer, "customer Offer");
  assert.deepEqual(
    customerSchemas.AddOn.required,
    ["code", "displayName", "price"],
    "customer AddOn keeps its required fields",
  );
  assertInlineProductFamilyId(customerSchemas.AddOn, "customer AddOn");
  assertOptionalOrderIdentity(customerSchemas.CustomerOrder, "CustomerOrder");
  assert.deepEqual(
    adminSchemas.AdminOrder.required,
    [
      "orderId",
      "subscriptionId",
      "tier",
      "addOnCodes",
      "total",
      "status",
      "revision",
      "createdAt",
      "updatedAt",
      "payment",
      "approval",
      "fulfillment",
      "audit",
    ],
    "AdminOrder keeps its required fields",
  );
  assertOptionalOrderIdentity(adminSchemas.AdminOrder, "AdminOrder");
  for (const [plane, names] of Object.entries({
    customer: ["PutBasketRequest", "CreateOrderRequest"],
    admin: ["DecisionRequest", "PlacementEvidenceRequest"],
  })) {
    const schemas = plane === "customer" ? customerSchemas : adminSchemas;
    for (const name of names) {
      const schema = schemas[name];
      for (const forbidden of [
        "tenantId",
        "tenantSlug",
        "actorId",
        "price",
        "total",
        "status",
        "offerId",
        "productFamilyId",
      ])
        assert.equal(forbidden in schema.properties, false, `${name} must not accept ${forbidden}`);
      assert.equal(schema.additionalProperties, false, `${name} rejects unknown properties`);
    }
  }
});

test("staged Admin catalog amendment stays non-live and structurally pinned", () => {
  validateStagedAdminCatalog(
    stagedDocument,
    ACTIVE_DOCUMENTS.get("customer.openapi.yaml"),
    ACTIVE_DOCUMENTS.get("admin.openapi.yaml"),
  );
});

test("staged Admin catalog amendment rejects drift and early activation", () => {
  const customer = ACTIVE_DOCUMENTS.get("customer.openapi.yaml");
  const admin = ACTIVE_DOCUMENTS.get("admin.openapi.yaml");
  const mutations = [
    [
      "documentation scope",
      (document) => {
        document["x-commerce-amendment"].documentationScope = "gateway";
      },
      /documentation scope must be loopback/u,
    ],
    [
      "changed permission",
      (document) => {
        document.paths[STAGED_ADMIN_CATALOG_PATH].get["x-required-permission"] =
          "CommerceOrdersDecide";
      },
      /permission must be CommerceOrdersRead/u,
    ],
    [
      "unapproved error status",
      (document) => {
        document.paths[STAGED_ADMIN_CATALOG_PATH].get.responses["404"] = {
          $ref: "#/components/responses/Forbidden",
        };
      },
      /must declare exactly 200, 400, 401, 403 and 503 responses/u,
    ],
    [
      "Offer missing required family",
      (document) => {
        document.components.schemas.Offer.required = [
          "offerId",
          "tier",
          "displayName",
          "basePrice",
          "addOns",
        ];
      },
      /Offer must require productFamilyId/u,
    ],
    [
      "AdminCatalog example missing family",
      (document) => {
        delete document.components.examples.AdminCatalog.value.offers[0].productFamilyId;
      },
      /AdminCatalog example: \$\.offers\[0\]\.productFamilyId is required/u,
    ],
    [
      "response schema sibling invalidates example",
      (document) => {
        document.paths[STAGED_ADMIN_CATALOG_PATH].get.responses["200"].content[
          "application/json"
        ].schema.type = "array";
      },
      /AdminCatalog example: \$ must be array/u,
    ],
    [
      "ProductFamilyId const",
      (document) => {
        document.components.schemas.ProductFamilyId.const = "postgresql";
      },
      /ProductFamilyId must remain extensible, not be restricted by const/u,
    ],
    [
      "TenantId enum",
      (document) => {
        document.components.schemas.TenantId.enum = ["0f0e0d0c-0b0a-4999-8877-665544332211"];
      },
      /TenantId must remain an unrestricted lowercase UUID, not an enum of particular UUIDs/u,
    ],
    [
      "staged wire structure drift",
      (document) => {
        document.components.schemas.Money.properties.amountMinor.multipleOf = 500;
      },
      /structural digest .* must equal the agreed staged OpenAPI structure/u,
    ],
  ];
  for (const [label, mutate, expected] of mutations) {
    const mutated = structuredClone(stagedDocument);
    mutate(mutated);
    assert.throws(() => validateStagedAdminCatalog(mutated, customer, admin), expected, label);
  }
  const activatedAdmin = structuredClone(admin);
  activatedAdmin.paths[STAGED_ADMIN_CATALOG_PATH] = {
    get: {
      operationId: "getAdminCommerceCatalog",
      tags: ["Admin catalog"],
      "x-required-permission": "CommerceOrdersRead",
      parameters: [{ $ref: "#/components/parameters/TenantId" }],
      responses: {
        200: {
          description: "A bounded catalog",
          content: {
            "application/json": {
              schema: { $ref: "#/components/schemas/AdminOrder" },
            },
          },
        },
        400: { $ref: "#/components/responses/ValidationProblem" },
        401: { $ref: "#/components/responses/Unauthenticated" },
        403: { $ref: "#/components/responses/Forbidden" },
        503: { $ref: "#/components/responses/Unavailable" },
      },
    },
  };
  assert.throws(
    () => validateStagedAdminCatalog(stagedDocument, customer, activatedAdmin),
    /active admin OpenAPI must not mount the staged catalog path before PF-2|active admin OpenAPI must not expose getAdminCommerceCatalog before PF-2/u,
  );
});

test("generated commerce clients keep only optional public additions and omit the staged GET", () => {
  const adminClient = fs.readFileSync(
    new URL("../../../src/apps/admin/src/server/commerce/api.generated.ts", import.meta.url),
    "utf8",
  );
  const storefrontClient = fs.readFileSync(
    new URL("../../../src/apps/storefront/src/server/commerce/api.generated.ts", import.meta.url),
    "utf8",
  );
  assert.doesNotMatch(
    adminClient,
    /getAdminCommerceCatalog|\/tenants\/\{tenantId\}\/catalog/u,
    "the generated Admin client must not expose the staged staff catalog operation before PF-2",
  );
  assert.match(
    adminClient,
    /offerId\?: string;/u,
    "the generated Admin client keeps the order offerId optional",
  );
  assert.match(
    adminClient,
    /productFamilyId\?: string;/u,
    "the generated Admin client keeps productFamilyId optional",
  );
  assert.match(
    storefrontClient,
    /productFamilyId\?: string;/u,
    "the generated Storefront client keeps productFamilyId optional",
  );
});
