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
function checkRoutes(routes) {
  assert.deepEqual(routes, [
    { edge: "customer", prefix: "/commerce", clusterId: "orders" },
    { edge: "admin", prefix: "/admin/commerce", clusterId: "orders" },
  ]);
  const ids = new Set();
  for (const [edge, document] of documents) {
    for (const [path, methods] of Object.entries(document.paths)) {
      const matches = routes.filter(({ prefix }) => path.startsWith(`/v1${prefix}/`));
      assert.equal(matches.length, 1, path);
      assert.equal(matches[0].edge, edge, path);
      for (const { operationId } of Object.values(methods)) {
        assert.ok(operationId && !ids.has(operationId), path);
        ids.add(operationId);
      }
    }
  }
}
test("every published operation belongs to one Orders audience", () => {
  assert.equal(topology.schemaVersion, 2);
  assert.deepEqual(Object.keys(topology).sort(), [
    "catalogue",
    "discovery",
    "routes",
    "schemaVersion",
    "tokenProfiles",
    "transportProfiles",
  ]);
  assert.equal(topology.discovery, "/openapi/index.json");
  checkRoutes(topology.routes);
});
test("reject ambiguous documents, duplicate prefixes, omissions and private routes", () => {
  assert.throws(() => parseTopology(String.raw`{"routes":[{"path":1,"p\u0061th":2}]}`), /unique/);
  const [first, second] = topology.routes;
  assert.throws(() => checkRoutes([first, first]));
  assert.throws(() => checkRoutes([first]));
  assert.throws(() => checkRoutes([first, { ...second, prefix: "/internal" }]));
  assert.throws(() => checkRoutes([{ ...first, clusterId: "licensing" }, second]));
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
