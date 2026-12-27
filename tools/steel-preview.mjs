import { execFile, spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { mkdirSync, readFileSync, renameSync, rmSync, writeFileSync } from "node:fs";
import { setTimeout as delay } from "node:timers/promises";
import { promisify } from "node:util";

import { targetId, viewerPage } from "./steel-viewer.mjs";

const exec = promisify(execFile);
const recordPath = ".artifacts/steel-preview.json";
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/;
const debug = "/v1/sessions/debug?interactive=true&showControls=true";
const applications = ["store", "admin", "aspire", "api", "admin-api", "auth"];

export function steelPorts(port) {
  if (!/^[1-9]\d{3,4}$/.test(port) || Number(port) > 65533)
    throw new Error("Invalid Steel port allocation.");
  return { api: Number(port) + 1, cdp: Number(port) + 2 };
}

// The nested Docker daemon shares the worker network. Skip the standalone
// image's fixed-port nginx relay. The private CLI pipe dies with the launcher,
// including on SIGKILL. Bound the container lifetime independently as well.
const boot = `
for db in "$HOME/.pki/nssdb" "$HOME/.local/share/pki/nssdb"; do
  mkdir -p "$db"
  certutil -N --empty-password -d "sql:$db"
  printf '%s' "$PREVIEW_CA" | certutil -A -d "sql:$db" -t 'C,,' -n commerce -a
done
exec node -e '
  const child = require("node:child_process").spawn(process.execPath, ["./api/build/index.js"], {
    stdio: ["ignore", "inherit", "inherit"]
  });
  child.on("exit", () => process.exit(1));
  process.stdin.resume().on("end", () => process.exit(0));
  setTimeout(() => process.exit(0), 4 * 3600000);
'`;

export function steelArgs({ port, entry, host, id }, name, image, ca) {
  const { api, cdp } = steelPorts(port);
  return [
    "run",
    "--rm",
    "--init",
    "-i",
    "--name",
    name,
    "--network",
    "host",
    "--memory",
    "1536m",
    "--cpus",
    "1.5",
    "--shm-size",
    "512m",
    "--security-opt",
    "no-new-privileges",
    "--log-driver",
    "none",
    ...applications.flatMap((app) => ["--add-host", `${host(app)}:127.0.0.${id + 1}`]),
    "-e",
    "HOST=127.0.0.1",
    "-e",
    `PORT=${api}`,
    "-e",
    "USE_SSL=true",
    "-e",
    `DOMAIN=${entry}/${port}`,
    "-e",
    `PREVIEW_CA=${ca}`,
    "-e",
    `CHROME_ARGS=--remote-debugging-address=127.0.0.1 --remote-debugging-port=${cdp}`,
    "--entrypoint",
    "sh",
    image,
    "-ec",
    boot,
  ];
}

export function sessionId({ entry, port }, page) {
  const prefix = `wss://${entry}/${port}/v1/sessions/cast/`;
  const url = page.match(/const baseWsUrl = '([^']+)';/)?.[1];
  const id = url?.slice(prefix.length);
  if (!url?.startsWith(prefix) || !uuid.test(id)) throw new Error("Unexpected Steel session.");
  return id;
}

function viewerDir(dir) {
  if (!/^\/tmp\/teck-preview-[a-zA-Z0-9]{6}$/.test(dir))
    throw new Error("Invalid Steel directory.");
  return `${dir}/viewer`;
}

export function viewer({ port, entry }, id, dir) {
  if (!uuid.test(id)) throw new Error("Invalid Steel session.");
  const { api } = steelPorts(port);
  const target = `reverse_proxy 127.0.0.1:${api} {
   header_up -Cookie
   header_up -Authorization
   header_up -Cf-*
   header_down -Set-Cookie
   header_down -Access-Control-*
  }`;
  return `{
 admin off
 auto_https off
 persist_config off
 log {
  exclude http.log.error
 }
}
:8080 {
 bind unix//run/teck-preview/browser-${port}.sock|0660
 header X-Frame-Options DENY
 header Content-Security-Policy "frame-ancestors 'none'"
 @start {
  host ${entry}
  method GET
  path /${port}/browser/
  not header Upgrade *
 }
 @view {
  host ${entry}
  method GET
  path /${port}/browser/${id}
  not header Upgrade *
 }
 @cast {
  host ${entry}
  method GET
  path /${port}/v1/sessions/cast/${id}
  header Origin https://${entry}
  header_regexp upgrade Upgrade (?i)^websocket$
  header_regexp connection Connection (?i)\\bupgrade\\b
 }
 handle @start {
  redir * /${port}/browser/${id} 302
 }
 handle @view {
  root * ${viewerDir(dir)}
  header Cache-Control "private, no-store"
  @follow query follow=1
  handle @follow {
   rewrite * /focus.txt
   file_server
  }
  handle {
   rewrite * /viewer.html
   file_server
  }
 }
 handle @cast {
  uri strip_prefix /${port}
  ${target}
 }
 handle {
  respond 404
 }
}`;
}

export function attach({ port, id, browser }, current) {
  const { cdp } = steelPorts(port);
  if (
    !uuid.test(id) ||
    !browser?.startsWith("/devtools/browser/") ||
    !uuid.test(browser.slice("/devtools/browser/".length)) ||
    current !== `ws://127.0.0.1:${cdp}${browser}`
  )
    throw new Error("Steel browser changed.");
  return ["--session", `steel-${id}`, "--cdp", current];
}

// The worker wrapper pins a new tab per task by default. This browser
// already belongs to one checkout, including across successive agent runs.
export function browserEnv(url, id, parent = process.env) {
  const env = { ...parent, AGENT_BROWSER_CDP: url, AGENT_BROWSER_SESSION: `steel-${id}` };
  delete env.MULTICA_TASK_ID;
  delete env.AGENT_BROWSER_PIN_TAB;
  delete env.AGENT_BROWSER_CDP_HEADERS;
  // Local launch flags conflict with attaching to an existing CDP browser.
  delete env.AGENT_BROWSER_CA_CERT;
  return env;
}

async function local(port, path, signal) {
  const response = await fetch(`http://127.0.0.1:${port}${path}`, {
    redirect: "error",
    signal: AbortSignal.any([signal, AbortSignal.timeout(3000)]),
  });
  if (!response.ok) throw new Error("Local Steel request failed.");
  return response;
}

// Chrome can start answering discovery before Steel registers its session.
export async function discover(options, signal) {
  const { api, cdp } = steelPorts(options.port);
  while (true) {
    signal.throwIfAborted();
    const version = await local(cdp, "/json/version", signal)
      .then((r) => r.json())
      .catch(() => null);
    if (version) {
      const page = await local(api, debug, signal)
        .then((r) => r.text())
        .catch(() => null);
      if (page) {
        const id = sessionId(options, page);
        const url = version.webSocketDebuggerUrl;
        const record = { id, port: options.port, browser: new URL(url).pathname };
        return { record, url, page, args: attach(record, url) };
      }
    }
    await delay(350, undefined, { signal });
  }
}

export function activeTarget({ tabs }) {
  const tab = tabs.find((item) => item.active);
  targetId(tab?.targetId);
  return tab;
}

export async function openTabs({ host }, run) {
  await run("open", `https://${host("store")}/`);
  const store = activeTarget(await run("tab"));
  if (!/^t[0-9]+$/.test(store.tabId)) throw new Error("Unknown Storefront tab.");
  const admin = await run("tab", "new", "--label", "admin", `https://${host("admin")}/`);
  const aspire = await run(
    "tab",
    "new",
    "--label",
    "aspire",
    `https://${host("aspire")}/__preview/login`,
  );
  await run("tab", store.tabId);
  return [store, admin, aspire].map((tab) => targetId(tab.targetId));
}

async function command(args, env, signal, ...operation) {
  const { stdout } = await exec("agent-browser", [...args, ...operation, "--json"], {
    env,
    signal,
    timeout: 30000,
  });
  const result = JSON.parse(stdout);
  if (!result.success) throw new Error("Steel browser command failed.");
  return result.data;
}

function publishFocus(dir, target) {
  const file = `${viewerDir(dir)}/focus.txt`;
  const next = `${file}.${randomUUID()}`;
  writeFileSync(next, targetId(target), { mode: 0o600, flag: "wx" });
  renameSync(next, file);
}

export async function launchSteel(options, certificates, dir, start, fail, signal) {
  const name = `teck-steel-${randomUUID()}`;
  const dockerfile = readFileSync("/etc/teck/Dockerfile.steel");
  console.log("Prepare the issue browser");
  const build = exec("docker", ["build", "-q", "--target", "issue", "-"], {
    signal,
    timeout: 240000,
  });
  build.child.stdin.on("error", fail);
  build.child.stdin.end(dockerfile);
  const image = (await build).stdout.trim();
  if (!/^sha256:[0-9a-f]{64}$/.test(image)) throw new Error("Steel build failed.");
  const ca = `${readFileSync(`${certificates}/ca.crt`, "utf8").split("-----END CERTIFICATE-----")[0]}-----END CERTIFICATE-----\n`;
  const stopped = () => fail(new Error("Steel stopped."));
  const timeout = setTimeout(() => fail(new Error("Steel startup timed out.")), 90000);
  try {
    start("docker", steelArgs(options, name, image, ca), "Start private issue browser", true).then(
      stopped,
      fail,
    );
    const { record, url, args, page } = await discover(options, signal);
    const { id } = record;
    const env = browserEnv(url, id);
    const targets = await openTabs(options, (...op) => command(args, env, signal, ...op));
    mkdirSync(viewerDir(dir), { mode: 0o700 });
    publishFocus(dir, targets[0]);
    writeFileSync(`${viewerDir(dir)}/viewer.html`, viewerPage(page, targets), {
      mode: 0o600,
      flag: "wx",
    });
    record.dir = dir;
    const file = `${dir}/Steel.Caddyfile`;
    writeFileSync(file, viewer(options, id, dir), { mode: 0o600, flag: "wx" });
    start(
      "caddy",
      ["run", "--config", file, "--adapter", "caddyfile"],
      "Connect private viewer",
    ).then(stopped, fail);
    mkdirSync(".artifacts", { recursive: true });
    const temporary = `${recordPath}.${id}`;
    writeFileSync(temporary, JSON.stringify(record), { mode: 0o600, flag: "wx" });
    renameSync(temporary, recordPath);
    return id;
  } finally {
    clearTimeout(timeout);
  }
}

export function clearSteel(id) {
  try {
    if (JSON.parse(readFileSync(recordPath, "utf8")).id === id) rmSync(recordPath);
  } catch (error) {
    if (error.code !== "ENOENT") console.error("Could not clear Steel session metadata.");
  }
}

if (import.meta.main) {
  try {
    const record = JSON.parse(readFileSync(recordPath, "utf8"));
    const { cdp } = steelPorts(record.port);
    const version = await (await local(cdp, "/json/version", AbortSignal.timeout(5000))).json();
    const args = attach(record, version.webSocketDebuggerUrl);
    const env = browserEnv(version.webSocketDebuggerUrl, record.id);
    const client = spawn("agent-browser", [...args, ...process.argv.slice(2)], {
      env,
      stdio: "inherit",
    });
    client.on("error", () => {
      process.exitCode = 1;
    });
    client.on("exit", async (code) => {
      process.exitCode = code ?? 1;
      if (code !== 0 || !record.dir) return;
      // A follow update must never turn a completed browser action into
      // an error or cause a caller to repeat that action.
      try {
        const { targetId } = activeTarget(
          await command(args, env, AbortSignal.timeout(2500), "tab"),
        );
        publishFocus(record.dir, targetId);
      } catch {
        console.error("Steel could not refresh the followed tab.");
      }
    });
  } catch {
    console.error("No active Steel preview for this checkout.");
    process.exitCode = 1;
  }
}
