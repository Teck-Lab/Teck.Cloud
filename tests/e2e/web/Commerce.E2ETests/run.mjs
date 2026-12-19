import { spawn, spawnSync } from "node:child_process";
import { randomBytes, randomUUID } from "node:crypto";
import {
  closeSync,
  constants as fsConstants,
  fstatSync,
  mkdirSync,
  mkdtempSync,
  openSync,
  rmSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as delay } from "node:timers/promises";
import {
  commerceResult,
  verifyCommerceResult,
} from "../../../../tools/verify-commerce-e2e-result.mjs";

const negative = process.argv.includes("--verify-failed-setup");
const root = resolve(import.meta.dirname, "../../../..");
const run = mkdtempSync(join(tmpdir(), "commerce-"));
const helperHome = join(run, "home");
mkdirSync(helperHome, { recursive: true, mode: 0o700 });
const discovery = join(run, "channel.json");
const ca = join(run, "ca.crt");
const controlToken = randomBytes(32).toString("hex");
const userPassword = randomBytes(32).toString("hex");
const env = {
  ...process.env,
  COMMERCE_E2E_CONTROL_TOKEN: controlToken,
  COMMERCE_E2E_DISCOVERY_FILE: discovery,
  COMMERCE_E2E_RUN_ID: process.env.GITHUB_RUN_ID
    ? `${process.env.GITHUB_RUN_ID}-${process.env.GITHUB_RUN_ATTEMPT}`
    : randomUUID(),
  COMMERCE_E2E_USER_PASSWORD: userPassword,
};
delete env.COMMERCE_E2E_CONTROL_URL;
const cancelled = new AbortController();
const cancel = () => cancelled.abort();
process.once("SIGINT", cancel);
process.once("SIGTERM", cancel);
const deadline = setTimeout(cancel, negative ? 340_000 : 860_000);

function parseControlOrigin(value) {
  if (!/^http:\/\/127\.0\.0\.1:[1-9][0-9]{0,4}\/?$/.test(value)) {
    throw new Error("Unsafe fixture control origin");
  }
  let url;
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

async function waitForDiscovery(file, signal) {
  for (;;) {
    let fd;
    try {
      fd = openSync(file, fsConstants.O_RDONLY | (fsConstants.O_NOFOLLOW ?? 0));
    } catch (error) {
      if (error?.code !== "ENOENT") throw error;
      await delay(200, undefined, { signal });
      continue;
    }
    try {
      const stat = fstatSync(fd);
      if (!stat.isFile() || (stat.mode & 0o777) !== 0o600) {
        throw new Error("Unsafe discovery channel");
      }
    } finally {
      closeSync(fd);
    }
    return;
  }
}

function start(command, args, environment, safe, onLine) {
  const child = spawn(command, args, {
    env: environment,
    cwd: root,
    stdio: ["ignore", "pipe", "ignore"],
  });
  const done = new Promise((resolve) => {
    child.once("error", () => resolve(1));
    child.once("exit", (code) => resolve(code ?? 1));
  });
  createInterface({ input: child.stdout }).on("line", (line) => {
    if (onLine?.(line)) return;
    if (safe.test(line)) console.log(line);
  });
  return { child, done };
}

async function stop(process, grace) {
  if (!process) return;
  const kill = setTimeout(() => process.child.kill("SIGKILL"), grace);
  try {
    return await process.done;
  } finally {
    clearTimeout(kill);
  }
}

function trustChromium() {
  const database = join(run, ".pki/nssdb");
  mkdirSync(database, { recursive: true, mode: 0o700 });
  for (const args of [
    ["-N", "--empty-password"],
    ["-A", "-n", "commerce", "-t", "C,,", "-i", ca],
  ]) {
    if (
      spawnSync("certutil", [...args, "-d", `sql:${database}`], { timeout: 10000, stdio: "ignore" })
        .status !== 0
    ) {
      throw new Error("NSS setup failed");
    }
  }
}

async function execute() {
  rmSync(commerceResult, { force: true });
  if (!env.TECK_REDIS_ADVERTISED_HOST) {
    console.error("Commerce requires TECK_REDIS_ADVERTISED_HOST");
    return false;
  }
  let resolveControl;
  let rejectControl;
  const controlReady = new Promise((resolve, reject) => {
    resolveControl = resolve;
    rejectControl = reject;
  });
  const helper = start(
    "dotnet",
    [
      "tests/fixtures/Commerce.Lifecycle/bin/Debug/net10.0/Commerce.Lifecycle.dll",
      ...(negative ? ["--verify-failed-setup"] : []),
    ],
    { ...env, HOME: helperHome, DOTNET_CLI_HOME: helperHome, SSL_CERT_FILE: ca },
    /^Commerce (?:trusted discovery|ready|starting|provisioning|withheld CA|dependency|owned stack|password only|failure|TECK_REDIS_ADVERTISED_HOST)[a-zA-Z0-9 ._:/-]*$/,
    (line) => {
      if (!line.startsWith("Commerce control ")) return false;
      try {
        resolveControl(parseControlOrigin(line.slice("Commerce control ".length)));
      } catch {
        rejectControl(new Error("Unsafe fixture control origin"));
      }
      return true;
    },
  );
  let controlUrl;
  let browser;
  let accepted = false;
  const abort = new Promise((resolve) =>
    cancelled.signal.addEventListener("abort", () => resolve(1), { once: true }),
  );
  try {
    if (negative) {
      accepted = (await Promise.race([helper.done, abort])) === 0;
    } else {
      const exited = helper.done.then(() => {
        cancel();
        return 1;
      });
      const setup = Promise.all([waitForDiscovery(discovery, cancelled.signal), controlReady])
        .then(([, origin]) => ({ origin }))
        .catch(() => ({ failed: true }));
      const ready = await Promise.race([
        setup,
        exited.then(() => ({ failed: true })),
        abort.then(() => ({ failed: true })),
      ]);
      if (ready.origin) {
        controlUrl = ready.origin;
        trustChromium();
        browser = start(
          "bun",
          [
            "run",
            "playwright",
            "test",
            "--config",
            join(import.meta.dirname, "playwright.config.ts"),
          ],
          { ...env, COMMERCE_E2E_CONTROL_URL: controlUrl },
          /^Commerce (?:shared|dedicated): [a-z ]{1,68}$/,
        );
        if ((await Promise.race([browser.done, exited, abort])) === 0) {
          verifyCommerceResult(commerceResult, env);
          accepted = true;
        }
      }
    }
  } finally {
    browser?.child.kill("SIGTERM");
    await stop(browser, 5000);
    if (controlUrl) {
      const result = await fetch(`${controlUrl}/shutdown`, {
        method: "POST",
        redirect: "error",
        headers: { authorization: `Bearer ${controlToken}` },
        signal: AbortSignal.timeout(3000),
      }).catch(() => undefined);
      if (!result?.ok) {
        accepted = false;
        helper.child.kill("SIGTERM");
      }
    } else if (!accepted) helper.child.kill("SIGTERM");
    if ((await stop(helper, 45000)) !== 0) accepted = false;
  }
  return accepted;
}

try {
  if (!(await execute())) throw new Error("Commerce acceptance failed");
  console.log(
    negative
      ? "Commerce failed setup verified and cleaned"
      : "Commerce executed 2: shared passed, dedicated passed",
  );
} catch {
  console.error("Commerce fixture or journey failed; no raw authentication reports retained");
  process.exitCode = 1;
} finally {
  clearTimeout(deadline);
  rmSync(run, { recursive: true, force: true });
}
