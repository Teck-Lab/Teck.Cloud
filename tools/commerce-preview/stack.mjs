import { execFileSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { request } from "node:https";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as delay } from "node:timers/promises";
import { escapeHtml, page } from "./routes.mjs";

export async function fullStack(host, sites, run, cleanup, signal) {
  if (!host) throw Error("Full-stack previews require a configured worker");
  const advertised =
    process.env.TECK_REDIS_ADVERTISED_HOST ||
    execFileSync(
      "docker",
      ["network", "inspect", "bridge", "--format", "{{(index .IPAM.Config 0).Gateway}}"],
      { encoding: "utf8", timeout: 10000 },
    ).trim();
  const folder = mkdtempSync(join(tmpdir(), "teck-review-"));
  cleanup.push(() => rmSync(folder, { recursive: true, force: true }));
  const home = join(folder, "home");
  mkdirSync(home, { mode: 0o700 });
  const channel = join(folder, "channel.json");
  const ca = join(folder, "ca.crt");
  const password = randomBytes(32).toString("hex");
  const env = {
    ...process.env,
    TECK_REDIS_ADVERTISED_HOST: advertised,
    // .NET uses the bracketed IPv6 literal when contacting the in-process Aspire controller.
    NO_PROXY: [process.env.NO_PROXY, "localhost", "127.0.0.1", "[::1]"].filter(Boolean).join(","),
    no_proxy: [process.env.no_proxy, "localhost", "127.0.0.1", "[::1]"].filter(Boolean).join(","),
    HOME: home,
    DOTNET_CLI_HOME: home,
    SSL_CERT_FILE: ca,
    COMMERCE_E2E_USER_PASSWORD: password,
    COMMERCE_E2E_CONTROL_TOKEN: randomBytes(32).toString("hex"),
    COMMERCE_E2E_DISCOVERY_FILE: channel,
  };
  writeFileSync(join(folder, "password"), password, { mode: 0o600 });
  const child = run(
    "dotnet",
    [
      "tests/fixtures/Commerce.Lifecycle/bin/Debug/net10.0/Commerce.Lifecycle.dll",
      "--preview",
      host,
    ],
    { env, stdio: ["ignore", "pipe", "ignore"] },
    true,
  );
  const lines = createInterface({ input: child.stdout });
  lines.on("line", (line) => {
    if (
      /^Commerce (?:ready|starting|provisioning|failure|owned stack|password only)[a-zA-Z0-9 ._-]*$/.test(
        line,
      )
    )
      console.log(line);
  });
  for (let i = 0; i < 320 && !existsSync(channel) && child.exitCode === null; i++)
    await delay(1000, null, { signal });
  if (!existsSync(channel))
    throw Error("Commerce did not become ready. Check preview:commerce build and Docker.");
  const data = JSON.parse(readFileSync(channel, "utf8"));
  const trust = readFileSync(ca);
  const destinations = {
    shop: data.storefront,
    staff: data.admin,
    identity: data.keycloak,
    payment: data.payment,
  };
  for (const url of [...Object.values(destinations), data.customerGateway, data.adminGateway]) {
    if (!/^https?:\/\/127\.0\.0\.1:\d+$/.test(url)) throw Error("Unexpected discovery endpoint");
  }
  console.log(
    "The reviewer can read the disposable fixture password on the worker at " +
      join(folder, "password"),
  );
  const check = async (url) =>
    new Promise((resolve) => {
      const q = request(`${url}/health/ready`, { ca: trust, timeout: 3000 }, (r) => {
        r.resume();
        resolve(r.statusCode === 200 ? "Ready" : "Unavailable");
      });
      q.on("error", () => resolve("Unavailable"))
        .on("timeout", () => q.destroy())
        .end();
    });
  async function dashboard() {
    const health = await Promise.all([check(data.customerGateway), check(data.adminGateway)]);
    // Enrollment completes a required action. Never redeem its authorization code.
    const enroll = new URL("/realms/commerce-admin/protocol/openid-connect/auth", sites.identity);
    enroll.search = new URLSearchParams({
      client_id: "admin-enrollment",
      response_type: "code",
      scope: "openid",
      redirect_uri: `${sites.commerce}/enrolled`,
      code_challenge_method: "S256",
      code_challenge: randomBytes(32).toString("base64url"),
    }).toString();
    return page(
      "Commerce",
      "<p>Isolated data · simulated payments · expires within four hours</p>" +
        '<article><a href="' +
        sites.shop +
        '">Open Storefront</a> · Customer gateway: ' +
        health[0] +
        "<p>Use the shared or dedicated customer with the matching organization name.</p></article>" +
        '<article><a href="' +
        sites.staff +
        '">Open Admin</a> · Admin gateway: ' +
        health[1] +
        `<p>First <a href="${escapeHtml(enroll.href)}">enroll an authenticator</a> as shared-staff or dedicated-staff. Then open Admin and use the next code.</p>` +
        Object.entries(data.tenants)
          .map(([name, id]) => `<p>${escapeHtml(name)} · <code>${escapeHtml(id)}</code></p>`)
          .join("") +
        "</article>" +
        "<p>Use the password from the private worker file indicated in the environment log. Never use real credentials.</p>",
    );
  }
  return { destinations, trust, dashboard };
}
