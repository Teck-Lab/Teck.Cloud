import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import fs from "node:fs";
import test from "node:test";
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
  "33e0448427f38beb88af62933580e46284c46a2d1a6af0d2b05271fea271bc8d";
const ADMIN_STRUCTURE_SHA256 = "321df8d16aafc210e7314ad3d7ceea2f638a6d974d90d28561c7eced6cdf3d00";
const FROZEN_OPENAPI_STRUCTURE_DIGESTS = new Map([
  ["customer.openapi.yaml", CUSTOMER_STRUCTURE_SHA256],
  ["admin.openapi.yaml", ADMIN_STRUCTURE_SHA256],
]);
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

for (const [file, expected] of FROZEN_OPENAPI_STRUCTURE_DIGESTS) {
  const document = parse(fs.readFileSync(new URL(`v1/${file}`, import.meta.url), "utf8"));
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
