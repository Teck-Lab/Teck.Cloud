import { execFile } from "node:child_process";
import { setTimeout as delay } from "node:timers/promises";
import { promisify } from "node:util";
import catalog from "./catalog.json" with { type: "json" };

const execute = promisify(execFile);
const stripe = "https://api.stripe.com";
const worker = "http://127.0.0.1:8083";
const productId = ({ key }) => `teck_${key.replaceAll("-", "_")}`;
const keys = catalog.map(({ key }) => ["lookup_keys[]", key]);

function cli(env) {
  return async (path, fields = [], idempotency) => {
    const args = [
      idempotency ? "post" : "get",
      path,
      "--color",
      "off",
      "--api-base",
      env.TECK_STRIPE_API_BASE ?? stripe,
    ];
    if (idempotency) args.push("--confirm", "-i", idempotency);
    for (const [key, value] of fields) args.push("-d", `${key}=${value}`);
    try {
      const { stdout } = await execute("stripe", args, {
        env: { ...env, STRIPE_NO_UPDATE_CHECK: "1", STRIPE_CLI_TELEMETRY_OPTOUT: "1" },
        timeout: 10000,
        windowsHide: true,
      });
      const result = JSON.parse(stdout);
      if (!result.error) return result;
    } catch {
      // CLI errors may contain credentials or response data.
    }
    throw new Error(
      `Stripe ${args[0]} ${path} failed. Check connectivity and sandbox key permissions.`,
    );
  };
}

function checkProduct(product, key) {
  if (product?.active !== true || product.livemode !== false || !product.id)
    throw new Error(`Inactive or invalid Stripe product for ${key}`);
}

async function readPrices(request) {
  const results = await Promise.all(
    ["true", "false"].map((active) =>
      request("/v1/prices", [...keys, ["active", active], ["expand[]", "data.product"]]),
    ),
  );
  if (results.some((r) => r.has_more || !Array.isArray(r.data)))
    throw new Error("Incomplete Stripe price list");
  const prices = results.flatMap((r) => r.data);
  const found = new Map();
  for (const { key, amount } of catalog) {
    const matches = prices.filter((p) => p.lookup_key === key);
    if (!matches.length) continue;
    const [p] = matches;
    if (
      matches.length !== 1 ||
      p.active !== true ||
      p.livemode !== false ||
      !/^price_[A-Za-z0-9_]+$/.test(p.id) ||
      p.unit_amount !== amount ||
      p.currency !== "usd" ||
      p.recurring?.interval !== "month" ||
      p.recurring.interval_count !== 1
    )
      throw new Error(
        `Incompatible Stripe sandbox price for ${key}. Resolve it explicitly before retrying.`,
      );
    checkProduct(p.product, key);
    found.set(key, {
      id: p.id,
      lookup_key: key,
      active: p.active,
      livemode: p.livemode,
      unit_amount: p.unit_amount,
      currency: p.currency,
      recurring: { interval: p.recurring.interval, interval_count: p.recurring.interval_count },
    });
  }
  return found;
}

async function readProducts(request, missing) {
  const result = await request(
    "/v1/products",
    missing.map((item) => ["ids[]", productId(item)]),
  );
  if (result.has_more || !Array.isArray(result.data))
    throw new Error("Incomplete Stripe product list");
  const products = new Map(result.data.map((p) => [p.id, p]));
  for (const item of missing)
    if (products.has(productId(item))) checkProduct(products.get(productId(item)), item.key);
  return products;
}

// A concurrent start may win the same creation. Never replay a failed write blindly.
async function create(request, path, fields, idempotency, readBack) {
  try {
    await request(path, Object.entries(fields), idempotency);
  } catch (error) {
    for (const ms of [100, 400, 1000]) {
      await delay(ms);
      if (await readBack()) return;
    }
    throw error;
  }
}

export async function seed(env, request = cli(env)) {
  const base = env.TECK_STRIPE_API_BASE ?? stripe;
  if (
    !/^(rk|sk)_test_.+/.test(env.STRIPE_API_KEY) ||
    (base !== stripe && !(base === worker && env.STRIPE_API_KEY === "rk_test_teck_worker_proxy"))
  )
    throw new Error("A Stripe sandbox key and supported API endpoint are required.");
  const { id } = await request("/v1/account");
  if (
    !/^acct_[a-zA-Z0-9]+$/.test(id) ||
    (env.EXPECTED_ACCOUNT !== undefined && env.EXPECTED_ACCOUNT !== id)
  )
    throw new Error("Stripe account verification failed.");
  // A Docker placeholder can hide the key type. Confirm the mode at Stripe before any write.
  if ((await request("/v1/balance")).livemode !== false)
    throw new Error("Stripe did not confirm test mode.");
  let prices = await readPrices(request);
  const missing = catalog.filter((item) => !prices.has(item.key));
  if (missing.length) {
    const products = await readProducts(request, missing);
    for (const item of missing) {
      const product = productId(item);
      if (!products.has(product)) {
        await create(
          request,
          "/v1/products",
          { id: product, name: item.name },
          `teck-product-${product}`,
          async () => (await readProducts(request, [item])).has(product),
        );
      }
      await create(
        request,
        "/v1/prices",
        {
          product,
          lookup_key: item.key,
          currency: "usd",
          unit_amount: item.amount,
          "recurring[interval]": "month",
        },
        `teck-price-${product}-usd-month-${item.amount}`,
        async () => (await readPrices(request)).has(item.key),
      );
    }
    prices = await readPrices(request);
    if (prices.size !== catalog.length)
      throw new Error("Stripe catalog incomplete after provisioning.");
  }
  return { account: { id }, prices: { data: [...prices.values()] } };
}

if (import.meta.main) {
  try {
    if (process.argv.includes("--ci") && !process.env.EXPECTED_ACCOUNT)
      throw new Error("Missing CI Stripe account ID.");
    console.log(JSON.stringify(await seed(process.env)));
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
