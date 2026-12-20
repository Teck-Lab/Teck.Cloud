import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import { once } from "node:events";
import {
  existsSync,
  linkSync,
  lstatSync,
  mkdirSync,
  readFileSync,
  unlinkSync,
  writeFileSync,
} from "node:fs";
import { createServer } from "node:http";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { hotReload } from "./hot.mjs";
import { previewHandler } from "./proxy.mjs";
import { declarations, explorer, origins, roles } from "./routes.mjs";
import { sample } from "./sample.mjs";
import { fullStack } from "./stack.mjs";

const [mode, checkout] = process.argv.slice(2).filter((arg) => arg !== "--hot");
const hot = process.argv.includes("--hot");
const id = checkout ?? randomBytes(16).toString("hex");
const cleanup = [];
const stopped = new AbortController();
const { signal } = stopped;
const stop = () => stopped.abort();
process.once("SIGTERM", stop);
process.once("SIGINT", stop);
const ttl = setTimeout(stop, 4 * 3600 * 1000);
ttl.unref();
process.env.NEXT_TELEMETRY_DISABLED = "1";
function run(exe, args, options = {}, persistent = false) {
  signal.throwIfAborted();
  const child = spawn(exe, args, { stdio: "inherit", detached: true, ...options });
  const done = once(child, "exit");
  cleanup.push(async () => {
    if (child.exitCode !== null || child.signalCode) return;
    child.kill("SIGTERM");
    await Promise.race([done, delay(45000, null, { ref: false })]);
    if (child.exitCode === null && !child.signalCode) process.kill(-child.pid, "SIGKILL");
  });
  if (!persistent) {
    const cancel = () => child.kill("SIGTERM");
    signal.addEventListener("abort", cancel, { once: true });
    return done.then(([code]) => {
      signal.removeEventListener("abort", cancel);
      if (code !== 0) throw Error(`${exe} failed`);
    });
  }
  done.then(
    () => {
      if (!signal.aborted) {
        process.exitCode = 1;
        stop();
      }
    },
    () => {
      process.exitCode = 1;
      stop();
    },
  );
  return child;
}
function prepare(host) {
  const file = ".multica/environments.toml";
  const current = existsSync(file) ? readFileSync(file, "utf8") : "";
  if (/^\s*\[environments\.(storefront|admin|api|commerce)\s*]/m.test(current))
    throw Error("Commerce environments already declared");
  mkdirSync(".multica", { recursive: true });
  writeFileSync(file, `\n${declarations(host, id, hot)}`, { flag: "a", mode: 0o600 });
  console.log("Prepared storefront, admin, api and commerce in this checkout.");
}
async function listen(handler, address, upgrade) {
  const server = createServer(handler);
  if (upgrade) server.on("upgrade", upgrade);
  server.listen(address);
  await once(server, "listening");
  cleanup.push(() => {
    server.close();
    server.closeAllConnections();
  });
}
async function main() {
  if (process.platform !== "linux") throw Error("Run previews on the Linux worker");
  if (mode === "build") {
    await run("bun", [
      "run",
      "nx",
      "run-many",
      "-t",
      "build",
      "-p",
      "storefront",
      "admin",
      "Commerce.Lifecycle",
      "--parallel=2",
    ]);
    await run("bun", ["run", "nx", "run", "keycloak-theme:container:build"]);
    return;
  }
  const local = !checkout && mode !== "prepare";
  const port = Number(process.env.MULTICA_PORT);
  const dir = `/tmp/teck-preview-${process.getuid()}`;
  if (!local) {
    const stat = lstatSync(dir);
    if (!stat.isDirectory() || stat.uid !== process.getuid() || (stat.mode & 0o077) !== 0)
      throw Error("Unsafe worker directory");
  }
  const host = local ? null : readFileSync(join(dir, "commerce-hostname"), "utf8").trim();
  if (mode === "prepare") return prepare(host);
  if (
    !roles.slice(0, 4).includes(mode) ||
    !/^[a-f0-9]{32}$/.test(id) ||
    !Number.isInteger(port) ||
    port < 1024 ||
    port > 65535 ||
    port === 48971
  )
    throw Error("Expected storefront, admin, api or commerce and a valid MULTICA_PORT");
  const sites = origins(host, port);
  const active = mode === "commerce" ? roles.slice(3) : [mode];
  let stack = { destinations: {} };
  if (mode === "commerce") stack = await fullStack(host, sites, run, cleanup, signal);
  else if (mode !== "api") {
    await run(process.execPath, ["src/packages/design-tokens/generate.mjs"]);
    stack.destinations[mode] = await sample(mode, run, cleanup, hot, sites[mode]);
  }
  signal.throwIfAborted();
  const handlers = new Map();
  const upgrade =
    hot && ["storefront", "admin"].includes(mode)
      ? hotReload(sites[mode], stack.destinations[mode], cleanup)
      : null;
  for (const role of active) {
    const html = role === "api" ? explorer : role === "commerce" ? stack.dashboard : null;
    const handler = previewHandler({ role, id, sites, stack, html });
    handlers.set(new URL(sites[role]).host, handler);
    if (!local) {
      const privatePath = join(dir, `${role}-${id}.sock`);
      const publicPath = join(dir, `${role}.sock`);
      await listen(handler, privatePath, upgrade);
      // An atomic hard link refuses a second checkout instead of taking over a live slot.
      linkSync(privatePath, publicPath);
      cleanup.push(() => unlinkSync(publicPath));
    }
  }
  await listen(
    (req, res) => {
      if (req.headers.host === `127.0.0.1:${port}` && req.url === `/ready/${id}`)
        return res.end("ready");
      const handler = local && handlers.get(req.headers.host);
      if (!handler) return res.writeHead(404).end();
      return handler(req, res);
    },
    { host: "127.0.0.1", port },
    local ? upgrade : null,
  );
  console.log(`Ready: ${sites[mode]}/_review/${id}`);
  if (!signal.aborted) await once(signal, "abort");
}
try {
  await main();
} catch (error) {
  if (!signal.aborted) {
    console.error(error.message);
    process.exitCode = 1;
  }
} finally {
  stop();
  for (const release of cleanup.reverse())
    try {
      await release();
    } catch {
      console.error("Preview cleanup failed");
      process.exitCode = 1;
    }
}
