import { spawn, spawnSync } from "node:child_process";
import { randomBytes, randomUUID } from "node:crypto";
import {
  closeSync,
  constants as fsConstants,
  fstatSync,
  mkdirSync,
  mkdtempSync,
  openSync,
  readFileSync,
  renameSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as delay } from "node:timers/promises";
import {
  commerceResult,
  verifyCommerceResult,
} from "../../../../tools/verify-commerce-e2e-result.mjs";
import { parseControlOrigin, parseDiscovery } from "./reporter.ts";

const negative = process.argv.includes("--verify-failed-setup");
const root = resolve(import.meta.dirname, "../../../..");
const run = mkdtempSync(join(tmpdir(), "commerce-"));
const helperHome = join(run, "home");
mkdirSync(helperHome, { recursive: true, mode: 0o700 });
const discovery = join(run, "channel.json");
const stage = join(run, "result.json");
const processGroups = process.platform !== "win32";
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
delete env.COMMERCE_E2E_DISCOVERY_JSON;
delete env.COMMERCE_E2E_RESULT_STAGE;
const cancelled = new AbortController();
const cancel = () => cancelled.abort();
process.on("SIGINT", cancel);
process.on("SIGTERM", cancel);
const deadline = setTimeout(cancel, negative ? 340_000 : 860_000);

async function readDiscovery(file, signal) {
  for (;;) {
    signal.throwIfAborted();
    let fd;
    try {
      fd = openSync(file, fsConstants.O_RDONLY | fsConstants.O_NOFOLLOW | fsConstants.O_NONBLOCK);
    } catch (error) {
      if (error?.code !== "ENOENT") throw error;
      await delay(200, undefined, { signal });
      continue;
    }
    let snapshot;
    try {
      const stat = fstatSync(fd);
      if (!stat.isFile() || (stat.mode & 0o7777) !== 0o600) {
        throw new Error("Unsafe discovery channel");
      }
      snapshot = readFileSync(fd, "utf8");
    } finally {
      closeSync(fd);
    }
    return parseDiscovery(snapshot);
  }
}

function start(command, args, environment, safe, { onLine, detached = false }) {
  const child = spawn(command, args, {
    env: environment,
    detached,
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

async function waitForExit(done, grace) {
  let timer;
  const timeout = new Promise((resolve) => {
    timer = setTimeout(() => resolve(null), grace);
  });
  try {
    return await Promise.race([done, timeout]);
  } finally {
    clearTimeout(timer);
  }
}

async function stopChild({ child, done }, grace) {
  const code = await waitForExit(done, grace);
  if (code !== null) return code;
  child.kill("SIGKILL");
  if ((await waitForExit(done, 2000)) === null) {
    child.stdout.destroy();
    child.unref();
  }
  return 1;
}

function signalGroup(pid, signal) {
  try {
    process.kill(-pid, signal);
    return true;
  } catch (error) {
    if (error.code === "ESRCH") return false;
    throw error;
  }
}

async function stopBrowser(browser) {
  if (!browser) return true;
  const { child } = browser;
  if (!child.pid) return false;
  if (!processGroups) {
    child.kill("SIGTERM");
    return (await stopChild(browser, 5000)) === 0;
  }
  // The launcher can exit while its Playwright workers still own the private run directory.
  for (const [signal, grace] of [
    ["SIGTERM", 5000],
    ["SIGKILL", 2000],
  ]) {
    if (!signalGroup(child.pid, signal)) return true;
    const until = performance.now() + grace;
    do {
      await delay(50);
      if (!signalGroup(child.pid, 0)) return true;
    } while (performance.now() < until);
  }
  return false;
}

function publish(result) {
  mkdirSync(dirname(commerceResult), { recursive: true });
  const temporary = `${commerceResult}.${randomUUID()}.new`;
  try {
    writeFileSync(temporary, JSON.stringify(result), { flag: "wx", mode: 0o600 });
    renameSync(temporary, commerceResult);
    verifyCommerceResult(commerceResult, env);
  } finally {
    rmSync(temporary, { force: true });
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
    {
      onLine(line) {
        if (!line.startsWith("Commerce control ")) return false;
        if (negative) return true;
        try {
          resolveControl(parseControlOrigin(line.slice("Commerce control ".length)));
        } catch {
          rejectControl(new Error("Unsafe fixture control origin"));
        }
        return true;
      },
    },
  );
  let controlUrl;
  let browser;
  let browserPassed = false;
  let cleaned = false;
  let shuttingDown = false;
  const abort = new Promise((resolve) =>
    cancelled.signal.addEventListener("abort", () => resolve(null), { once: true }),
  );
  try {
    if (negative) {
      await Promise.race([helper.done, abort]);
    } else {
      helper.done.then(() => {
        if (!shuttingDown) cancel();
      });
      const ready = await Promise.race([
        Promise.all([readDiscovery(discovery, cancelled.signal), controlReady]).catch(() => null),
        abort,
      ]);
      if (ready) {
        const [snapshot, origin] = ready;
        controlUrl = origin;
        trustChromium();
        cancelled.signal.throwIfAborted();
        browser = start(
          "bun",
          [
            "run",
            "playwright",
            "test",
            "--config",
            join(import.meta.dirname, "playwright.config.ts"),
          ],
          {
            ...env,
            COMMERCE_E2E_CONTROL_URL: controlUrl,
            COMMERCE_E2E_DISCOVERY_JSON: JSON.stringify(snapshot),
            COMMERCE_E2E_RESULT_STAGE: stage,
          },
          /^Commerce (?:shared|dedicated): (?:[a-z ]{1,48} (?:complete|failed)|passed|failed|skipped|timedOut|interrupted|correlation (?:unavailable|[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}))$/,
          { detached: processGroups },
        );
        browserPassed = (await Promise.race([browser.done, abort])) === 0;
      }
    }
  } finally {
    const stopped = await stopBrowser(browser).catch(() => false);
    if (!stopped) {
      browser.child.stdout.destroy();
      browser.child.unref();
    }
    shuttingDown = true;
    let shutdown = negative && !cancelled.signal.aborted;
    if (controlUrl) {
      const result = await fetch(`${controlUrl}/shutdown`, {
        method: "POST",
        redirect: "error",
        headers: { authorization: `Bearer ${controlToken}` },
        signal: AbortSignal.timeout(3000),
      }).catch(() => undefined);
      shutdown = result?.ok === true;
    }
    if (!shutdown) {
      cancel();
      helper.child.kill("SIGTERM");
    }
    const code = await stopChild(helper, 45000);
    cleaned = stopped && shutdown && code === 0 && !cancelled.signal.aborted;
  }
  if (!cleaned || (!negative && !browserPassed)) return false;
  return negative || verifyCommerceResult(stage, env);
}

try {
  const result = await execute().finally(() => rmSync(run, { recursive: true, force: true }));
  if (!result || cancelled.signal.aborted) throw new Error("Commerce acceptance failed");
  if (!negative) publish(result);
  console.log(
    negative
      ? "Commerce failed setup verified and cleaned"
      : "Commerce executed 2: shared passed, dedicated passed",
  );
} catch {
  rmSync(commerceResult, { force: true });
  console.error("Commerce fixture or journey failed; no raw authentication reports retained");
  process.exitCode = 1;
} finally {
  clearTimeout(deadline);
}
