import { createHash, createHmac, randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import { setTimeout as delay } from "node:timers/promises";
import { type Browser, expect, type Page, test } from "@playwright/test";
import { parseControlOrigin, parseDiscovery, uuid } from "./reporter.js";

type Tier = "shared" | "dedicated";
const discovery = process.env.COMMERCE_E2E_DISCOVERY_JSON;
if (!discovery) throw new Error("Missing private Commerce discovery snapshot");
const run = parseDiscovery(discovery);
const controlChannel = process.env.COMMERCE_E2E_CONTROL_URL;
const controlToken = process.env.COMMERCE_E2E_CONTROL_TOKEN;
const userPassword = process.env.COMMERCE_E2E_USER_PASSWORD;
if (!controlChannel || !controlToken || !userPassword) {
  throw new Error("Missing private Commerce fixture channel");
}
const credential = /^[0-9a-f]{64}$/;
if (!credential.test(controlToken) || !credential.test(userPassword)) {
  throw new Error("Invalid private Commerce fixture credentials");
}
const control = parseControlOrigin(controlChannel);
const validatedToken: string = controlToken;
const validatedPassword: string = userPassword;

const download = (page: Page) => page.getByRole("link", { name: "Download license" });
const button = (page: Page, name: string) => page.getByRole("button", { name, exact: true });
const status = (page: Page, text: string) => page.getByText(text, { exact: true });

async function noOperatorActions(page: Page) {
  const name = /provision|delete|mark[ -]?paid|force[ -]?ready/i;
  await expect(page.getByRole("button", { name }).or(page.getByRole("link", { name }))).toHaveCount(
    0,
  );
}

function totp(secret: string, counter: number) {
  const bytes = Buffer.alloc(8);
  bytes.writeBigUInt64BE(BigInt(counter));
  const digest = createHmac("sha256", secret).update(bytes).digest();
  const code = (digest.readUInt32BE(digest[digest.length - 1] & 15) & 0x7fffffff) % 1_000_000;
  return String(code).padStart(6, "0");
}

async function credentials(page: Page, username: string, realm: string) {
  const field = page.locator("input[name=username]");
  await field.waitFor();
  const destination = new URL(page.url());
  expect(destination.origin).toBe(run.keycloak);
  expect(destination.pathname.startsWith(`/realms/commerce-${realm}/`)).toBe(true);
  await field.fill(username);
  const submit = page.locator("input[type=submit],button[type=submit]").first();
  const password = page.locator("input[name=password]");
  if ((await password.count()) === 0) await submit.click();
  await password.fill(validatedPassword);
  await submit.click();
}

async function enroll(browser: Browser, username: string) {
  const context = await browser.newContext();
  try {
    const page = await context.newPage();
    const uri = new URL("/realms/commerce-admin/protocol/openid-connect/auth", run.keycloak);
    uri.search = new URLSearchParams({
      client_id: "admin-enrollment",
      response_type: "code",
      scope: "openid",
      redirect_uri: `${control}/enrolled`,
      code_challenge_method: "S256",
      code_challenge: createHash("sha256")
        .update(randomBytes(32).toString("base64url"))
        .digest("base64url"),
    }).toString();
    await page.goto(uri.href);
    await credentials(page, username, "admin");
    const secret = await page.locator("input[name=totpSecret]").inputValue();
    const counter = Math.floor(Date.now() / 30_000);
    await page.locator("input[name=totp]").fill(totp(secret, counter));
    await page.locator("input[name=userLabel]").fill("Commerce acceptance");
    await page.locator("#saveTOTPBtn").click();
    await page.waitForURL((url) => url.origin === control && url.pathname === "/enrolled");
    return { secret, counter };
  } finally {
    await context.close();
  }
}

async function login(
  page: Page,
  username: string,
  tier?: Tier,
  otp?: { secret: string; counter: number },
) {
  const app = tier ? run.storefront : run.admin;
  const target = tier ? "/catalog" : "/orders";
  await page.goto(`${app}/sign-in?returnTo=${target}`);
  if (tier) await expect(page.getByLabel("Organization alias")).toHaveCount(0);
  await button(page, "Continue with Keycloak").click();
  await credentials(page, username, tier ? "customer" : "admin");
  if (otp) {
    const field = page.locator("input[name=otp]");
    await field.waitFor();
    // Keycloak rejects a second use of the enrollment counter.
    await delay(Math.max(0, (otp.counter + 1) * 30_000 + 1000 - Date.now()));
    const counter = Math.max(otp.counter + 1, Math.floor(Date.now() / 30_000));
    await field.fill(totp(otp.secret, counter));
    await page.locator("#kc-login").click();
  }
  await page.waitForURL((url) => url.origin === app && url.pathname === target);
  const sidebar = page.getByRole("complementary");
  await expect(button(page, "Toggle navigation")).toHaveAttribute("aria-expanded", "true");
  await expect(sidebar.getByRole("link", { name: tier ? "Catalog" : "Orders" })).toHaveAttribute(
    "aria-current",
    "page",
  );
  await expect(sidebar.getByRole("separator")).toBeVisible();
  await expect(sidebar.getByPlaceholder("Search", { exact: true })).toHaveCount(tier ? 0 : 1);
  await expect(sidebar.getByRole("region", { name: "Profile" })).toBeVisible();
  await sidebar.getByRole("button", { name: "Profile" }).click();
  await expect(page.getByRole("menuitem", { name: "Log out" })).toBeVisible();
  await page.keyboard.press("Escape");
  await expect(sidebar.getByLabel("Tenant", { exact: true })).toHaveCount(tier ? 1 : 0);
  const prefix = tier ? "teck-storefront" : "teck-admin";
  expect(
    (await page.context().cookies(app)).some(
      (cookie) =>
        cookie.httpOnly && cookie.name.startsWith(prefix) && cookie.name.includes("session"),
    ),
  ).toBe(true);
}

async function pending(page: Page, state: string, order?: string) {
  await expect(status(page, state)).toBeVisible();
  await expect(download(page)).toHaveCount(0);
  await noOperatorActions(page);
  if (order) {
    const response = await page.context().request.get(`${run.storefront}/orders/${order}/license`, {
      maxRedirects: 0,
    });
    expect(response.status()).toBe(404);
    expect(await response.text()).toBe("License not available.");
    expect(response.headers()["content-disposition"]).toBeUndefined();
  }
}

async function openCheckout(page: Page) {
  await page.waitForURL(
    (url) =>
      url.origin === run.payment ||
      (url.origin === run.storefront && url.pathname.startsWith("/orders/")),
  );
  let orderId: string | undefined;
  await expect(async () => {
    const url = new URL(page.url());
    if (url.origin === run.storefront) {
      orderId ??= url.pathname.split("/").at(-1);
      expect(url.pathname).toBe(`/orders/${orderId}`);
      await page.reload();
      await pending(page, "Payment pending");
      await button(page, "Resume checkout").click();
    }
    await expect(button(page, "Pay")).toBeVisible({ timeout: 2000 });
  }).toPass({ timeout: 45_000, intervals: [1000, 2000] });
  const payment = new URL(page.url());
  expect(payment.origin).toBe(run.payment);
  expect(payment.protocol).toBe("https:");
  expect(payment.pathname).toMatch(/^\/c\/pay\/cs_test_/);
  await page.getByRole("link", { name: "Return without paying" }).click();
  await page.waitForURL(
    (url) => url.origin === run.storefront && url.pathname.startsWith("/orders/"),
  );
  const id = new URL(page.url()).pathname.slice("/orders/".length);
  expect(id).toMatch(uuid);
  if (orderId) expect(id).toBe(orderId);
  await pending(page, "Payment pending", id);
  await page.reload();
  await button(page, "Resume checkout").click();
  await page.waitForURL(payment.href);
  await button(page, "Pay").click();
  await page.waitForURL(`${run.storefront}/orders/${id}`);
  await waitForStatus(page, "Approval pending");
  await pending(page, "Approval pending", id);
  return id;
}

async function waitForStatus(page: Page, text: string) {
  await expect
    .poll(
      async () => {
        await page.reload();
        try {
          await page
            .getByRole("heading", { name: "Order", exact: true })
            .waitFor({ state: "visible", timeout: 5000 });
          return status(page, text).isVisible();
        } catch {
          return false;
        }
      },
      { timeout: 75_000, intervals: [1000, 2000] },
    )
    .toBe(true);
}

async function openStaffOrder(page: Page, tier: Tier, order: string) {
  await page.getByLabel("Organization name").fill(tier);
  await button(page, "Search organizations").click();
  const result = page.getByRole("listitem").filter({ hasText: run.tenants[tier] });
  await expect(result).toContainText(tier);
  await result.getByRole("link", { name: "Open workspace" }).click();
  await page.waitForURL(
    (url) => url.origin === run.admin && url.pathname === `/orders/${run.tenants[tier]}`,
  );
  await expect(page.getByRole("heading", { name: tier, exact: true })).toBeVisible();
  await page.getByRole("link", { name: order, exact: true }).click();
  await expect(page.getByRole("heading", { name: order })).toBeVisible();
  const purchase = page
    .locator("article")
    .filter({ has: page.getByRole("heading", { name: "Purchase", exact: true }) });
  await expect(purchase).toBeVisible();
  await expect(purchase.getByText("Product family", { exact: true })).toBeVisible();
  await expect(purchase.getByText("PostgreSQL", { exact: true })).toBeVisible();
  await expect(purchase.getByText("Original offer", { exact: true })).toBeVisible();
  await expect(purchase.getByText(`postgres-${tier}-monthly`, { exact: true })).toBeVisible();
  await expect(
    purchase.getByText(tier === "dedicated" ? "Dedicated" : "Shared", { exact: true }),
  ).toBeVisible();
  await expect(
    purchase.getByText(tier === "dedicated" ? "$35.00" : "$10.00", { exact: true }),
  ).toBeVisible();
  await pending(page, "Approval pending");
}

async function openStaffOffers(page: Page, tier: Tier) {
  await page.getByRole("link", { name: "Offers", exact: true }).click();
  await page.waitForURL((url) => url.origin === run.admin && url.pathname === "/offers");
  await page.getByLabel("Tenant UUID").fill(run.tenants[tier]);
  await button(page, "Open tenant").click();
  await expect(page.getByRole("heading", { name: "Offers", exact: true })).toBeVisible();
  const offerName =
    tier === "dedicated" ? "PostgreSQL dedicated monthly" : "PostgreSQL shared monthly";
  const card = page
    .locator("article")
    .filter({ has: page.getByRole("heading", { name: offerName, exact: true }) });
  await expect(card).toBeVisible();
  const offerFacts = card.locator("dl").first();
  await expect(offerFacts.getByText("PostgreSQL", { exact: true })).toBeVisible();
  await expect(card.getByText(`postgres-${tier}-monthly`, { exact: true })).toBeVisible();
  await expect(
    card.getByText(tier === "dedicated" ? "Dedicated" : "Shared", { exact: true }),
  ).toBeVisible();
  await expect(
    card.getByText(tier === "dedicated" ? "$30.00" : "$10.00", { exact: true }),
  ).toBeVisible();
  if (tier === "dedicated") {
    await expect(
      card.getByRole("heading", { name: "Eligible add-ons", exact: true }),
    ).toBeVisible();
    await expect(card.getByText("Read replica access", { exact: true })).toBeVisible();
    await expect(card.getByText("replicaReadAccess", { exact: true })).toBeVisible();
    await expect(card.getByText("$5.00", { exact: true })).toBeVisible();
    await expect(
      page.getByRole("heading", { name: "PostgreSQL shared monthly", exact: true }),
    ).toBeVisible();
  } else {
    await expect(card.getByRole("heading", { name: "Eligible add-ons", exact: true })).toHaveCount(
      0,
    );
    await expect(
      page.getByRole("heading", { name: "PostgreSQL dedicated monthly", exact: true }),
    ).toHaveCount(0);
  }
  for (const control of [
    page.getByRole("button", { name: /publish|unpublish|edit|create|delete|archive/i }),
    page.getByRole("link", { name: /publish|unpublish|edit|create|delete|archive/i }),
  ]) {
    await expect(control).toHaveCount(0);
  }
}

async function readOnly(page: Page, evidence: boolean, placement: string) {
  const submit = button(page, evidence ? "Record evidence" : "Approve");
  await expect(submit).toBeVisible();
  if (evidence) {
    await page.getByLabel("Placement UUID").fill(placement);
    await page.getByLabel("Manual evidence reference").fill("evidence://ops/unauthorized");
  } else {
    await page.getByLabel("Decision reason").fill("Unauthorized decision");
  }
  await submit.click();
  await expect(page.getByText("You do not have permission to record this change.")).toBeVisible();
}

async function customerDenied(browser: Browser, username: string, alias: Tier, order: string) {
  const context = await browser.newContext();
  try {
    const page = await context.newPage();
    await login(page, username, alias);
    await expect(button(page, "Save selection")).toBeVisible();
    const path = `${run.storefront}/orders/${order}`;
    await page.goto(path);
    await expect(page.getByRole("heading", { name: "Order not found" })).toBeVisible();
    await expect(download(page)).toHaveCount(0);
    await expect(page.getByText(order)).toHaveCount(0);
    expect((await context.request.get(`${path}/license`)).status()).toBe(404);
  } finally {
    await context.close();
  }
}

async function verifyLicense(page: Page, tier: Tier, order: string, subscription: string) {
  await waitForStatus(page, "Active");
  const received = page.waitForEvent("download");
  await download(page).click();
  const file = await received;
  const documentText = readFileSync(await file.path(), "utf8");
  await file.delete();
  const {
    revision,
    expires_at: expiry,
    ...claims
  } = await page.evaluate((xml) => {
    const document = new DOMParser().parseFromString(xml, "application/xml");
    return Object.fromEntries(
      [
        "tenant_id",
        "order_id",
        "subscription_id",
        "tier",
        "add_on_codes",
        "revision",
        "key_id",
        "expires_at",
      ].map((key) => {
        const nodes = document.querySelectorAll(`Attribute[name="${key}"]`);
        return [key, nodes.length === 1 ? nodes[0].textContent : null];
      }),
    );
  }, documentText);
  expect(claims).toEqual({
    tenant_id: run.tenants[tier],
    order_id: order,
    subscription_id: subscription,
    tier,
    add_on_codes: tier === "dedicated" ? "replicaReadAccess" : "",
    key_id: "K1",
  });
  expect(revision).toMatch(/^[1-9][0-9]*$/);
  const expiresAt = Date.parse(expiry ?? "");
  expect(Number.isFinite(expiresAt)).toBe(true);
  expect(expiresAt).toBeGreaterThan(Date.now());
}

for (const tier of ["shared", "dedicated"] as const) {
  test(tier, async ({ browser, page }) => {
    const staff = await browser.newContext();
    const reader = await browser.newContext();
    try {
      await test.step("customer login and selection", async () => {
        await login(page, tier, tier);
        await page.getByRole("radio", { name: `PostgreSQL ${tier} monthly` }).check();
        if (tier === "dedicated")
          await page.getByRole("checkbox", { name: "Read replica access" }).check();
        await button(page, "Save selection").click();
        const total = tier === "shared" ? "$10.00" : "$35.00";
        await expect(status(page, `Basket saved. Current total ${total}.`)).toBeVisible();
        await noOperatorActions(page);
        await button(page, "Basket").click();
        const drawer = page.getByRole("dialog", { name: "Basket" });
        await expect(drawer.getByText(total, { exact: true }).last()).toBeVisible();
        await expect(drawer.getByText("Read replica access")).toHaveCount(
          tier === "dedicated" ? 1 : 0,
        );
        const checkout = drawer.getByRole("button", { name: "Checkout", exact: true });
        await expect(checkout).toBeEnabled();
        if (tier === "dedicated") {
          await checkout.click();
        } else {
          await drawer.getByRole("link", { name: "Go to basket" }).click();
          await button(page, "Proceed to checkout").click();
        }
      });
      const order = await test.step("checkout replay and signed payment", () => openCheckout(page));
      test.info().annotations.push({ type: "commerce-correlation", description: order });
      const path = `${run.admin}/orders/${run.tenants[tier]}/${order}`;
      await test.step("storefront session denied by admin", async () => {
        const sibling = await page.context().newPage();
        expect(
          (await sibling.context().cookies(run.admin)).some(
            (c) => c.name.startsWith("teck-storefront") && c.name.includes("session"),
          ),
        ).toBe(true);
        await sibling.goto(path);
        await expect(
          sibling
            .getByRole("link", { name: "Sign in" })
            .or(sibling.getByRole("heading", { name: "Sign in" }))
            .first(),
        ).toBeVisible();
        await expect(sibling.getByText(order)).toHaveCount(0);
        expect(
          (await sibling.context().cookies(run.admin)).some(
            (c) => c.name.startsWith("teck-admin") && c.name.includes("session"),
          ),
        ).toBe(false);
        await sibling.close();
      });
      const admin = await staff.newPage();
      const viewer = await reader.newPage();
      await test.step("fresh admin and reader mfa", async () => {
        await Promise.all(
          (
            [
              [admin, "staff"],
              [viewer, "reader"],
            ] as const
          ).map(async ([staffPage, role]) => {
            const user = `${tier}-${role}`;
            await login(staffPage, user, undefined, await enroll(browser, user));
          }),
        );
      });
      await test.step("staff offers catalog", () => openStaffOffers(admin, tier));
      await test.step("staff and reader order family", async () => {
        await admin.getByRole("link", { name: "Orders", exact: true }).click();
        await admin.waitForURL((url) => url.origin === run.admin && url.pathname === "/orders");
        await Promise.all([
          openStaffOrder(admin, tier, order),
          openStaffOrder(viewer, tier, order),
        ]);
      });
      await test.step("live tenant list keeps product family and tier", async () => {
        await admin.goto(`${run.admin}/orders?tenantId=${run.tenants[tier]}`);
        await expect(
          admin.getByRole("columnheader", { name: "Product family", exact: true }),
        ).toBeVisible();
        const listRow = admin.getByRole("row").filter({ hasText: order });
        await expect(listRow).toContainText("PostgreSQL");
        await expect(listRow).toContainText(tier === "dedicated" ? "Dedicated" : "Shared");
      });
      await test.step("work queue drilldown", async () => {
        await admin.goto(`${run.admin}/orders/queue`);
        await expect(
          admin.getByRole("heading", { name: "Order work queue", exact: true }),
        ).toBeVisible();
        const row = admin.getByRole("row").filter({ hasText: order });
        await expect(row).toContainText("Awaiting approval");
        await row.getByRole("link", { name: order, exact: true }).click();
        await expect(admin.getByRole("heading", { name: order })).toBeVisible();
        await expect(admin.getByRole("link", { name: "Back to work queue" })).toBeVisible();
        await pending(admin, "Approval pending");
      });
      await test.step("exact order lookup", async () => {
        await admin.goto(`${run.admin}/orders`);
        await admin.getByLabel("Exact order ID").fill(order);
        await button(admin, "Find order organization").click();
        await expect(
          admin.getByRole("heading", { name: "Order organization", exact: true }),
        ).toBeVisible();
        await admin.getByRole("link", { name: "Open workspace" }).click();
        await admin.waitForURL(
          (url) => url.origin === run.admin && url.pathname === `/orders/${run.tenants[tier]}`,
        );
        await expect(admin.getByRole("heading", { name: tier, exact: true })).toBeVisible();
        await admin.getByRole("link", { name: order, exact: true }).click();
        await expect(admin.getByRole("heading", { name: order })).toBeVisible();
        await expect(admin.getByRole("link", { name: "Back to workspace" })).toBeVisible();
        await pending(admin, "Approval pending");
        await admin.getByRole("link", { name: "Back to workspace" }).click();
        await expect(admin.getByRole("heading", { name: tier, exact: true })).toBeVisible();
        await admin.getByRole("link", { name: "Back to lookup" }).click();
        await expect(
          admin.getByRole("heading", { name: "Order organization", exact: true }),
        ).toBeVisible();
        await admin.getByRole("link", { name: "Open order detail" }).click();
        await expect(admin.getByRole("heading", { name: order })).toBeVisible();
        await expect(admin.getByRole("link", { name: "Back to lookup" })).toBeVisible();
        await pending(admin, "Approval pending");
        await admin.getByRole("link", { name: "Back to lookup" }).click();
        await expect(admin).toHaveURL(`${run.admin}/orders?orderId=${order}`);
        await expect(
          admin.getByRole("heading", { name: "Order organization", exact: true }),
        ).toBeVisible();
        await admin.getByRole("link", { name: "Open order detail" }).click();
        await expect(admin.getByRole("heading", { name: order })).toBeVisible();
        await pending(admin, "Approval pending");
      });
      await test.step("read access does not cross tenant boundaries", async () => {
        const other = tier === "shared" ? "dedicated" : "shared";
        await viewer.goto(`${run.admin}/orders/${run.tenants[other]}/${order}`);
        await expect(
          viewer.getByText("This order is not available for the selected tenant."),
        ).toBeVisible();
        await expect(viewer.getByText(order)).toHaveCount(0);
        await expect(button(viewer, "Approve")).toHaveCount(0);
        await viewer.goto(path);
        await expect(viewer.getByRole("heading", { name: order })).toBeVisible();
        await pending(viewer, "Approval pending");
      });
      const placement = run.placements[tier];
      await test.step("reader decision denied", () => readOnly(viewer, false, placement));
      await test.step("staff approval and audit", async () => {
        const reason = `Approve ${tier} acceptance`;
        await admin.getByLabel("Decision reason").fill(reason);
        await button(admin, "Approve").click();
        await expect(status(admin, "Readiness pending")).toBeVisible();
        await admin.reload();
        const entry = admin.getByRole("listitem").filter({ hasText: reason });
        await expect(entry).toContainText("Approved");
        await expect(entry).toContainText(/Actor .+/);
        await expect(entry.locator("time")).toHaveAttribute("datetime", /\d{4}-/);
        await page.reload();
        await pending(page, "Readiness pending", order);
        await viewer.reload();
        await pending(viewer, "Readiness pending");
      });
      await test.step("reader evidence denied", () => readOnly(viewer, true, placement));
      const subscription = await test.step("operator binding and evidence", async () => {
        const bound = await fetch(`${control}/bind-placement?tier=${tier}&orderId=${order}`, {
          method: "POST",
          headers: { authorization: `Bearer ${validatedToken}` },
          redirect: "error",
          signal: AbortSignal.timeout(50_000),
        });
        expect(bound.status).toBe(200);
        const { subscriptionId } = await bound.json();
        expect(subscriptionId).toMatch(uuid);
        await admin.getByLabel("Placement UUID").fill(placement);
        await admin.getByLabel("Manual evidence reference").fill(`evidence://ops/${tier}`);
        await button(admin, "Record evidence").click();
        await expect(admin.getByText(placement, { exact: true })).toBeVisible();
        await noOperatorActions(admin);
        return subscriptionId;
      });
      await test.step("active signed license", () =>
        verifyLicense(page, tier, order, subscription));
      await test.step("subject and tenant isolation", async () => {
        const other = tier === "shared" ? "dedicated" : "shared";
        await customerDenied(browser, `${tier}-peer`, tier, order);
        await customerDenied(browser, other, other, order);
      });
    } finally {
      await Promise.all([staff.close(), reader.close()]);
    }
  });
}
