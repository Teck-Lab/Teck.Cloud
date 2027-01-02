import assert from "node:assert/strict";
import test from "node:test";
import { seed } from "./stripe/seed.mjs";

const env = { STRIPE_API_KEY: `rk_test_${crypto.randomUUID()}`, EXPECTED_ACCOUNT: "acct_ci" };
function sandbox() {
  const products = new Map(),
    prices = new Map(),
    writes = [];
  let live = false;
  async function request(path, fields, idempotency) {
    if (path === "/v1/account") return { id: "acct_ci" };
    if (path === "/v1/balance") return { livemode: live };
    if (!idempotency) {
      const query = new URLSearchParams(fields);
      if (path === "/v1/products")
        return {
          data: query
            .getAll("ids[]")
            .map((id) => products.get(id))
            .filter(Boolean),
        };
      assert.equal(path, "/v1/prices");
      const data = query
        .getAll("lookup_keys[]")
        .map((key) => prices.get(key))
        .filter((p) => p && String(p.active) === query.get("active"));
      return { data: structuredClone(data) };
    }
    const p = Object.fromEntries(fields);
    writes.push({ path, idempotency, p });
    if (path === "/v1/products") {
      if (products.has(p.id)) throw new Error("concurrent product");
      const product = { id: p.id, active: true, livemode: false };
      products.set(p.id, product);
      return product;
    }
    assert.equal(path, "/v1/prices");
    assert.equal(p.transfer_lookup_key, undefined);
    if (prices.has(p.lookup_key)) throw new Error("concurrent price");
    const price = {
      id: `price_${prices.size}`,
      active: true,
      livemode: false,
      product: products.get(p.product),
      lookup_key: p.lookup_key,
      currency: p.currency,
      unit_amount: Number(p.unit_amount),
      recurring: { interval: p["recurring[interval]"], interval_count: 1 },
    };
    prices.set(p.lookup_key, price);
    return price;
  }
  return {
    products,
    prices,
    writes,
    request,
    setLive: () => {
      live = true;
    },
  };
}

test("Stripe creates the full catalog once and repairs missing entries without new products", async () => {
  const s = sandbox();
  const first = await seed(env, s.request);
  assert.equal(first.account.id, "acct_ci");
  assert.deepEqual(
    Object.fromEntries(first.prices.data.map((p) => [p.lookup_key, p.unit_amount])),
    {
      "postgres-shared-monthly": 1000,
      "postgres-dedicated-monthly": 3000,
      replicaReadAccess: 500,
    },
  );
  assert.equal(new Set(s.writes.map((w) => w.idempotency)).size, 6);
  assert.deepEqual(await seed(env, s.request), first);
  assert.equal(s.writes.length, 6);
  s.prices.delete("replicaReadAccess");
  await seed(env, s.request);
  assert.equal(s.writes.length, 7);
  assert.equal(s.writes.at(-1).path, "/v1/prices");
});

test("Stripe concurrent starts converge on the same three prices", async () => {
  const s = sandbox();
  const results = await Promise.all(Array.from({ length: 5 }, () => seed(env, s.request)));
  for (const result of results) assert.deepEqual(result, results[0]);
  assert.equal(s.products.size, 3);
  assert.equal(s.prices.size, 3);
  assert.equal(new Set(s.writes.map((w) => w.idempotency)).size, 6);
});

test("Stripe refuses live mode, invalid endpoints and wrong CI accounts before writes", async () => {
  const s = sandbox();
  for (const patch of [
    { STRIPE_API_KEY: "sk_live_invalid" },
    { TECK_STRIPE_API_BASE: "https://other.invalid" },
    { TECK_STRIPE_API_BASE: "http://127.0.0.1:8083" },
    { EXPECTED_ACCOUNT: "acct_wrong" },
    { EXPECTED_ACCOUNT: "" },
  ]) {
    await assert.rejects(seed({ ...env, ...patch }, s.request));
  }
  s.setLive();
  await assert.rejects(seed(env, s.request), /test mode/);
  assert.equal(s.writes.length, 0);
});

test("Stripe validates every existing price before creating anything missing", async () => {
  for (const patch of [
    { unit_amount: 2 },
    { currency: "eur" },
    { active: false },
    { livemode: true },
    { product: { active: false } },
    { recurring: { interval: "year", interval_count: 1 } },
  ]) {
    const s = sandbox();
    await seed(env, s.request);
    s.prices.delete("postgres-shared-monthly");
    Object.assign(s.prices.get("replicaReadAccess"), patch);
    s.writes.length = 0;
    await assert.rejects(seed(env, s.request), /replicaReadAccess/);
    assert.equal(s.writes.length, 0);
  }
});

test("Stripe can start with catalog read access alone once prices exist", async () => {
  const s = sandbox();
  const expected = await seed(env, s.request);
  const local = {
    STRIPE_API_KEY: "rk_test_teck_worker_proxy",
    TECK_STRIPE_API_BASE: "http://127.0.0.1:8083",
  };
  const result = await seed(local, (path, fields, write) => {
    assert.equal(write, undefined);
    assert.ok(["/v1/account", "/v1/balance", "/v1/prices"].includes(path));
    return s.request(path, fields);
  });
  assert.deepEqual(result, expected);
});

test("Stripe refuses to use an archived product or incomplete result before any write", async () => {
  const s = sandbox();
  s.products.set("teck_replicaReadAccess", {
    id: "teck_replicaReadAccess",
    active: false,
    livemode: false,
  });
  await assert.rejects(seed(env, s.request), /replicaReadAccess/);
  await assert.rejects(
    seed(env, (path, fields) =>
      path === "/v1/prices" ? { has_more: true, data: [] } : s.request(path, fields),
    ),
    /Incomplete/,
  );
  assert.equal(s.writes.length, 0);
});
