import { createHash, createHmac, randomBytes } from "node:crypto";
import { readFileSync } from "node:fs";
import { setTimeout as delay } from "node:timers/promises";
import { type Browser, expect, type Page, test } from "@playwright/test";

type Tier = "shared" | "dedicated";
const discovery = process.env.COMMERCE_E2E_DISCOVERY_FILE;
const controlChannel = process.env.COMMERCE_E2E_CONTROL_URL;
const controlToken = process.env.COMMERCE_E2E_CONTROL_TOKEN;
const userPassword = process.env.COMMERCE_E2E_USER_PASSWORD;
if (!discovery || !controlChannel || !controlToken || !userPassword) {
  throw new Error("Missing private Commerce fixture channel");
}
const credential = /^[0-9a-f]{64}$/;
if (!credential.test(controlToken) || !credential.test(userPassword)) {
  throw new Error("Invalid private Commerce fixture credentials");
}
function parseControlOrigin(value: string) {
  if (!/^http:\/\/127\.0\.0\.1:[1-9][0-9]{0,4}\/?$/.test(value)) {
    throw new Error("Unsafe fixture control origin");
  }
  let url: URL;
  try {
    url = new URL(value);
  } catch {
    throw new Error("Unsafe fixture control origin");
  }
  const port = Number(url.port);
  if (
    url.protocol !== "http:" ||
    url.hostname !== "127.0.0.1" ||
    !Number.isInteger(port) ||
    port < 1 ||
    port > 65535 ||
    url.username ||
    url.password ||
    url.pathname !== "/" ||
    url.search ||
    url.hash
  ) {
    throw new Error("Unsafe fixture control origin");
  }
  return url.origin;
}
const control = parseControlOrigin(controlChannel);
const validatedToken: string = controlToken;
const validatedPassword: string = userPassword;
const run: {
  storefront: string;
  admin: string;
  keycloak: string;
  payment: string;
  tenants: Record<Tier, string>;
  placements: Record<Tier, string>;
} = JSON.parse(readFileSync(discovery, "utf8"));

const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/;
const download = (page: Page) => page.getByRole("link", { name: "Download license" });
const button = (page: Page, name: string) => page.getByRole("button", { name, exact: true });
const status = (page: Page, text: string) => page.getByText(text, { exact: true });

async function noOperatorActions(page: Page) {
  const name = /provision|delete|mark[ -]?paid|force[ -]?ready/i;
  await expect(page.getByRole("button", { name }).or(page.getByRole("link", { name }))).toHaveCount(
    0,
  );
}

function totp(secret: string) {
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(Date.now() / 30_000)));
  const digest = createHmac("sha256", secret).update(counter).digest();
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
    await page.locator("input[name=totp]").fill(totp(secret));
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
  if (tier) await page.getByLabel("Organization alias").fill(tier);
  await button(page, "Continue with Keycloak").click();
  await credentials(page, username, tier ? "customer" : "admin");
  if (otp) {
    const field = page.locator("input[name=otp]");
    await field.waitFor();
    // Keycloak rejects a second use of the enrollment counter.
    await delay(Math.max(0, (otp.counter + 1) * 30_000 + 1000 - Date.now()));
    await field.fill(totp(otp.secret));
    await page.locator("#kc-login").click();
  }
  await page.waitForURL((url) => url.origin === app && url.pathname === target);
  const prefix = tier ? "teck-storefront" : "teck-admin";
  expect(
    (await page.context().cookies(app)).some(
      (cookie) =>
        cookie.httpOnly && cookie.name.startsWith(prefix) && cookie.name.includes("session"),
    ),
  ).toBe(true);
}

async function pending(page: Page, state: string) {
  await expect(status(page, state)).toBeVisible();
  await expect(download(page)).toHaveCount(0);
  await noOperatorActions(page);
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
  await pending(page, "Payment pending");
  await page.reload();
  await button(page, "Resume checkout").click();
  await page.waitForURL(payment.href);
  await button(page, "Pay").click();
  await page.waitForURL(`${run.storefront}/orders/${id}`);
  await waitForStatus(page, "Approval pending");
  await pending(page, "Approval pending");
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
  await page.getByLabel("Tenant UUID").fill(run.tenants[tier]);
  await button(page, "Open tenant").click();
  await page.getByRole("link", { name: order, exact: true }).click();
  await expect(page.getByRole("heading", { name: order })).toBeVisible();
  await pending(page, "Approval pending");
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
  const claims = await page.evaluate((xml) => {
    const document = new DOMParser().parseFromString(xml, "application/xml");
    return Object.fromEntries(
      ["tenant_id", "order_id", "subscription_id", "tier", "add_on_codes"].map((key) => {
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
  });
}

for (const tier of ["shared", "dedicated"] as const) {
  test(tier, async ({ browser, page }) => {
    expect(run.tenants.shared).not.toBe(run.tenants.dedicated);
    expect(run.placements.shared).not.toBe(run.placements.dedicated);
    const staff = await browser.newContext();
    const reader = await browser.newContext();
    try {
      await test.step("customer login and selection", async () => {
        await login(page, tier, tier);
        await page.getByRole("radio", { name: `PostgreSQL ${tier} monthly` }).check();
        if (tier === "dedicated")
          await page.getByRole("checkbox", { name: "Read replica access" }).check();
        await button(page, "Save selection").click();
        await expect(page.getByText(/Basket saved/)).toBeVisible();
        await noOperatorActions(page);
        await page.getByRole("link", { name: "Go to basket" }).click();
        await button(page, "Proceed to checkout").click();
      });
      const order = await test.step("checkout replay and signed payment", () => openCheckout(page));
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
            await openStaffOrder(staffPage, tier, order);
          }),
        );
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
        await pending(page, "Readiness pending");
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
