import assert from "node:assert/strict";
import fs from "node:fs";
import test from "node:test";

import { parse } from "yaml";

const source = fs.readFileSync(new URL("v1/edge-topology.json", import.meta.url), "utf8");
function parseTopology(text) {
  const json = JSON.parse(text);
  parse(text, { uniqueKeys: true });
  return json;
}
const topology = parseTopology(source);
const documents = ["customer", "admin"].map((edge) => [
  edge,
  parse(fs.readFileSync(new URL(`v1/${edge}.openapi.yaml`, import.meta.url), "utf8")),
]);
const expectedRoutes = documents.flatMap(([edge, document]) =>
  Object.entries(document.paths).flatMap(([path, methods]) =>
    Object.entries(methods).map(([method, { operationId }]) => ({
      edge,
      path,
      method: method.toUpperCase(),
      operationId,
      clusterId: "orders-v1",
    })),
  ),
);
function checkRoutes(routes) {
  const expected = new Map(expectedRoutes.map((r) => [r.operationId, r]));
  for (const route of routes) {
    const id = route.operationId;
    assert.ok(expected.has(id), `duplicate or unknown operation ${id}`);
    assert.ok(
      topology.documents.some((d) => d.clusterId === route.clusterId),
      `unknown cluster ${route.clusterId}`,
    );
    assert.equal(route.clusterId, "orders-v1", `only Orders can serve ${id}`);
    assert.deepEqual(route, expected.get(id), `route ${id}`);
    expected.delete(id);
  }
  assert.equal(expected.size, 0, `missing routes for ${[...expected.keys()]}`);
}
test("every published operation maps exactly once to Orders", () => {
  assert.equal(topology.schemaVersion, 1);
  assert.deepEqual(Object.keys(topology).sort(), [
    "catalogue",
    "documents",
    "routes",
    "schemaVersion",
    "tokenProfiles",
    "transportProfiles",
  ]);
  assert.deepEqual(
    new Set(topology.documents),
    new Set(
      ["orders", "licensing"].map((service) => ({
        service,
        majorVersion: 1,
        clusterId: `${service}-v1`,
        documentId: `${service}-v1`,
        documentPath: `/openapi/${service}-v1.json`,
      })),
    ),
  );
  checkRoutes(topology.routes);
});
test("reject ambiguous documents, duplicate operations, omissions and private routes", () => {
  assert.throws(() => parseTopology(String.raw`{"routes":[{"path":1,"p\u0061th":2}]}`), /unique/);
  const [first, ...rest] = topology.routes;
  assert.throws(() => checkRoutes([first, first]), /duplicate/);
  assert.throws(() => checkRoutes(rest), /missing routes/);
  assert.throws(() => checkRoutes([{ ...first, clusterId: "orders-v9" }]), /unknown cluster/);
  assert.throws(() => checkRoutes([{ ...first, clusterId: "licensing-v1" }]), /only Orders/);
});
test("realm, requester and workload identities stay bound to the correct audience", () => {
  assert.deepEqual(
    new Set(topology.tokenProfiles),
    new Set(
      [
        ["commerce-customer", "storefront", "commerce-orders-http", "commerce-customer-gateway"],
        ["commerce-admin", "admin", "commerce-orders-http", "commerce-admin-gateway"],
        [
          "commerce-admin",
          "commerce-orders-workload",
          "commerce-licensing-grpc",
          "commerce-orders-workload",
        ],
        [
          "commerce-admin",
          "commerce-licensing-workload",
          "commerce-orders-grpc",
          "commerce-licensing-workload",
        ],
      ].map(([realm, requester, audience, authorizedParty]) => ({
        realm,
        requester,
        audience,
        authorizedParty,
      })),
    ),
  );
});
test("only loopback fixtures allow cleartext and the Admin catalogue stays private", () => {
  assert.deepEqual(
    new Set(topology.transportProfiles),
    new Set(
      [
        ["storefront", "commerce-customer-gateway", "http", "never"],
        ["admin", "commerce-admin-gateway", "http", "never"],
        ["commerce-customer-gateway", "commerce-orders-http", "http", "loopback-only"],
        ["commerce-admin-gateway", "commerce-orders-http", "http", "loopback-only"],
        ["commerce-orders-workload", "commerce-licensing-grpc", "grpc", "loopback-only"],
        ["commerce-licensing-workload", "commerce-orders-grpc", "grpc", "loopback-only"],
      ].map(([from, to, wire, fixtureCleartext]) => ({
        from,
        to,
        wire,
        fixtureCleartext,
        protectedScheme: "https",
      })),
    ),
  );
  assert.deepEqual(topology.catalogue, {
    scheme: "https",
    auth: "anonymous",
    customer: { listener: "gateway", client: "storefront-scalar" },
    admin: { listener: "loopback", client: "admin-scalar" },
  });
});
