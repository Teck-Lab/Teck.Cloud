import assert from "node:assert/strict";
import { once } from "node:events";
import { createServer } from "node:http";
import test from "node:test";
import { previewHandler } from "./commerce-preview/proxy.mjs";
import { allowed, apiModel, declarations, origins } from "./commerce-preview/routes.mjs";

test("Multica binds four distinct environments to a worker and checkout", () => {
  const config = declarations("preview-one.example.org", "e".repeat(32));
  for (const role of ["storefront", "admin", "commerce", "api"]) {
    assert.ok(config.includes(`[environments.${role}]`));
    assert.ok(config.includes(`https://${role}-preview-one.example.org/_review/${"e".repeat(32)}`));
  }
  assert.equal(config.match(/ttl = "4h"/g).length, 4);
  assert.equal(
    declarations("preview-one.example.org", "e".repeat(32), true).match(/ --hot/g).length,
    2,
  );
  assert.throws(() => origins("preview-x.example.org/path"));
  assert.throws(() => declarations("preview-x.example.org", ".."));
});
test("the public surface excludes internal controls and the Keycloak admin realm", () => {
  for (const route of [
    "/admin",
    "/realms/master",
    "/realms/commerce-admin/../master",
    "/realms/commerce-admin/%2e%2e/master",
    "/realms/commerce-customer/protocol/openid-connect/token",
  ])
    assert.equal(allowed("identity", route), false);
  assert.ok(allowed("identity", "/realms/commerce-customer/protocol/openid-connect/auth?state=a"));
  assert.ok(allowed("payment", "/c/pay/cs_test_example"));
  assert.equal(allowed("payment", "/checkout/sessions"), false);
  assert.equal(allowed("shop", "//localhost:99"), false);
  assert.equal(allowed("shop", "/_next/webpack-hmr"), false);
  assert.equal(allowed("shop", "/_next/hmr"), false);
});
test("the API explorer is derived from both versioned gateway contracts", () => {
  const docs = apiModel();
  assert.ok(docs.customer.paths["/v1/commerce/orders"]);
  assert.ok(docs.admin.paths["/v1/admin/commerce/tenants/{tenantId}/orders"]);
});

test("the proxy keeps query, action body and app cookies, refusing foreign writes and expired links", async (t) => {
  async function listen(handler) {
    const server = createServer(handler);
    server.listen(0, "127.0.0.1");
    await once(server, "listening");
    t.after(() => server.close());
    return `http://127.0.0.1:${server.address().port}`;
  }
  const identity = "https://127.0.0.1:41444";
  const shop = await listen(async (req, res) => {
    const chunks = [];
    for await (const part of req) chunks.push(part);
    res.writeHead(200, {
      "content-type": "application/json",
      "set-cookie": ["app=ok; HttpOnly", "blocked=value; Domain=example.org"],
      "x-action-redirect": `${identity}/realms/commerce-customer/protocol/openid-connect/auth`,
    });
    res.end(
      JSON.stringify([
        req.url,
        Buffer.concat(chunks).toString(),
        req.headers.cookie,
        req.headers["next-action"],
        req.headers.authorization,
      ]),
    );
  });
  const sites = { identity: "https://identity-preview-one.example.org" };
  let handler;
  sites.shop = await listen((req, res) => handler(req, res));
  handler = previewHandler({
    role: "shop",
    id: "a".repeat(32),
    sites,
    stack: { destinations: { shop, identity } },
  });
  assert.equal((await fetch(`${sites.shop}/_review/stale`)).status, 404);
  assert.equal(
    (await fetch(sites.shop, { method: "POST", headers: { origin: "https://other.example.org" } }))
      .status,
    403,
  );
  const response = await fetch(`${sites.shop}/basket?item=1`, {
    method: "POST",
    headers: {
      cookie: "CF_Authorization=private; app=sample",
      origin: sites.shop,
      "next-action": "save",
      authorization: "private",
    },
    body: "input",
  });
  assert.equal(response.headers.get("referrer-policy"), "same-origin");
  assert.deepEqual(response.headers.getSetCookie(), ["app=ok; HttpOnly"]);
  assert.ok(response.headers.get("x-action-redirect").startsWith(sites.identity));
  assert.deepEqual(await response.json(), ["/basket?item=1", "input", "app=sample", "save", null]);
});
