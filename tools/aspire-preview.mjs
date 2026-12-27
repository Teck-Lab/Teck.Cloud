import { execFile, spawn } from "node:child_process";
import { once } from "node:events";
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createServer, request } from "node:http";
import { createServer as lock } from "node:net";
import { homedir } from "node:os";
import { resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { promisify } from "node:util";
import { clearSteel, launchSteel } from "./steel-preview.mjs";

const exec = promisify(execFile);
const shared = "/run/teck-preview";
const project = resolve("src/aspire/Teck.Cloud.AppHost/Teck.Cloud.AppHost.csproj");

// Abstract sockets are process-owned and disappear on crash. The two checkouts
// must share the full worker's network namespace. They never share an AppHost.
export async function reserve(scope = "teck-commerce-preview") {
  for (const id of [1, 2]) {
    const server = lock((socket) => socket.destroy());
    try {
      if (process.platform === "linux") server.listen(`\0${scope}-${id}`);
      else server.listen(`\\\\.\\pipe\\${scope}-${id}`);
      await once(server, "listening");
      return { id, close: () => server.close() };
    } catch (error) {
      if (error.code !== "EADDRINUSE") throw error;
    }
  }
  throw new Error("Both preview slots are occupied. Existing previews were left running.");
}

export function preview(port, domain, id) {
  if (
    !/^[1-9]\d{3,4}$/.test(port) ||
    Number(port) > 65535 ||
    domain !== "tecklab.dk" ||
    ![1, 2].includes(id)
  ) {
    throw new Error("Expected the configured remote worker and an allocated Multica port.");
  }
  return { id, port, host: (name) => `${name}-${id}.${domain}`, entry: `preview.${domain}` };
}

function upstream(value, secure = true) {
  const url = new URL(value);
  if (
    url.protocol !== (secure ? "https:" : "http:") ||
    !["localhost", "127.0.0.1"].includes(url.hostname) ||
    !url.port ||
    url.username ||
    url.password
  )
    throw new Error("Unexpected preview upstream.");
  return `127.0.0.1:${url.port}`;
}

// The dashboard sees the token only on the private hop. Access authenticates
// the reviewer before the connector can reach either Unix socket.
export function render({ id, port, host, entry }, routes, dashboard, steel = false) {
  const url = new URL(dashboard);
  const dash = upstream(dashboard);
  const token = url.searchParams.get("t");
  if (url.pathname !== "/login" || !token || !/^[-a-zA-Z0-9._~+/=]+$/.test(token))
    throw new Error("Missing Aspire login URL.");
  const dir = routes.certificates;
  if (!/^\/tmp\/teck-commerce-[a-zA-Z0-9_-]+$/.test(dir))
    throw new Error("Invalid preview certificate path.");
  const proxy = (target, secure = true) => `reverse_proxy ${secure ? "https://" : ""}${target} {
   header_up -X-Forwarded-Prefix
   header_up X-Forwarded-Port 443
   header_up X-Forwarded-Proto https
   header_up X-Forwarded-Host {host}
   ${
     secure
       ? `header_up Host ${target}
   transport http {
     tls_trust_pool file ${dir}/ca.crt
   }`
       : ""
   }
 }`;
  const payment = proxy(upstream(routes.payment));
  const auth = proxy(upstream(routes.auth));
  return `{
  admin off
  auto_https off
  persist_config off
  log {
    level ERROR
    exclude http.log.error
  }
}
:8080 {
 bind unix//run/teck-preview/entry-${port}.sock|0660 unix//run/teck-preview/slot-${id}.sock|0660
 @open {
   host ${entry}
   path /${port}/
 }
 @dashboard host ${host("aspire")}
 @auth host ${host("auth")}
 @store host ${host("store")}
 @admin host ${host("admin")}
 @customer host ${host("api")}
 @staff host ${host("admin-api")}
 handle @open {
   redir https://${host("aspire")}/__preview/login 302
 }
 handle @dashboard {
   rewrite /__preview/login /login?t=${encodeURIComponent(token)}
   ${proxy(dash)}
 }
 handle @auth {
   ${auth}
 }
 handle @store {
   handle /c/pay/* {
     ${payment}
   }
   handle {
     ${proxy(upstream(routes.store, false), false)}
   }
 }
 handle @admin {
   @enrollment path /enroll /enrolled
   handle @enrollment {
     ${payment}
   }
   handle {
     ${proxy(upstream(routes.admin, false), false)}
   }
 }
 handle @customer {
   ${proxy(upstream(routes.customer))}
 }
 handle @staff {
   ${proxy(upstream(routes.staff))}
 }
 handle {
   respond 404
 }
}
https://${host("auth")} {
 bind 127.0.0.${id + 1}
 tls ${dir}/preview.crt ${dir}/preview.key
 ${auth}
}
${
  steel
    ? `${["store", "admin", "api", "admin-api", "aspire"].map((name) => `https://${host(name)}`).join(", ")} {
 bind 127.0.0.${id + 1}
 tls ${dir}/preview.crt ${dir}/preview.key
 reverse_proxy unix//run/teck-preview/slot-${id}.sock
}`
    : ""
}
`;
}

async function dashboard() {
  const { stdout } = await exec(
    "aspire",
    ["ps", "--format", "Json", "--nologo", "--non-interactive"],
    { timeout: 10000 },
  );
  const entries = stdout.trim() ? JSON.parse(stdout) : [];
  return entries.find((item) => item.appHostPath && resolve(item.appHostPath) === project)
    ?.dashboardUrl;
}

// On Linux, dev-certs reports partial trust unless OpenSSL also searches the
// user's development certificates. Preserve the worker's existing root paths.
export function previewCertDirs(home, existing) {
  const trust = `${home}/.aspnet/dev-certs/trust`;
  return [...new Set([trust, ...(existing || "/etc/ssl/certs").split(":")])].join(":");
}

// Keep children in Multica's foreground process group. Never pipe Aspire's
// login URL, TLS paths, environment or generated Caddy configuration to issue logs.
async function launch() {
  const steel = process.argv.includes("--steel");
  if (steel && !existsSync("/etc/teck/Dockerfile.steel"))
    throw new Error("Deploy the Steel-enabled worker before selecting Live Preview.");
  let browser;
  const { MULTICA_PORT: port, TECK_PREVIEW_DOMAIN: domain } = process.env;
  if (process.platform !== "linux" || !existsSync(shared))
    throw new Error("Run this environment on the full remote worker.");
  const slot = await reserve();
  const dir = mkdtempSync("/tmp/teck-preview-");
  const env = {
    ...process.env,
    SSL_CERT_DIR: previewCertDirs(homedir(), process.env.SSL_CERT_DIR),
    TECK_PREVIEW_RUN: dir,
    TECK_PREVIEW_SLOT: String(slot.id),
  };
  const children = new Set();
  const lifecycle = new AbortController();
  const { signal } = lifecycle;
  const stop = () => lifecycle.abort();
  process.once("SIGTERM", stop);
  process.once("SIGINT", stop);
  function start(command, args, stage, pipe = false) {
    signal.throwIfAborted();
    console.log(stage);
    const child = spawn(command, args, {
      env,
      stdio: pipe ? ["pipe", "ignore", "ignore"] : "ignore",
    });
    children.add(child);
    const done = once(child, "exit")
      .then(([code]) => {
        if (code !== 0 && !signal.aborted) throw new Error(`${stage} failed (exit ${code}).`);
      })
      .finally(() => children.delete(child));
    return done;
  }
  const fail = (error) => lifecycle.abort(error);
  const ready = createServer((request, response) => {
    response.writeHead(request.url === "/ready" ? 200 : 503);
    response.end();
  });
  try {
    const options = preview(port, domain, slot.id);
    if (await dashboard())
      throw new Error("This checkout already has an AppHost. Reuse its environment.");
    const { stdout } = await exec(
      "docker",
      ["network", "inspect", "bridge", "--format", "{{(index .IPAM.Config 0).Gateway}}"],
      { timeout: 10000 },
    );
    env["Parameters__redis-advertised-host"] = stdout.trim();
    await start(
      "dotnet",
      ["dev-certs", "https", "--trust"],
      "Prepare HTTPS development certificate",
    );
    await start("bun", ["install", "--frozen-lockfile"], "Restore web dependencies");
    await start(
      "dotnet",
      ["restore", "Teck.Cloud.slnx", "--locked-mode"],
      "Restore .NET dependencies",
    );
    await start(
      "node",
      ["src/apps/keycloak-theme/image/build.mjs", "--if-changed"],
      "Prepare isolated Keycloak theme",
    );
    start(
      "aspire",
      [
        "run",
        "--isolated",
        "--apphost",
        project,
        "--launch-profile",
        "https",
        "--non-interactive",
        "--nologo",
      ],
      "Launch isolated Commerce AppHost",
    ).then(() => fail(new Error("AppHost stopped.")), fail);
    const waitFor = async (file) => {
      while (!existsSync(`${dir}/${file}`)) await delay(400, undefined, { signal });
    };
    const timeout = setTimeout(() => fail(new Error("Commerce startup timed out.")), 600000);
    timeout.unref();
    await waitFor("routes");
    const routes = JSON.parse(readFileSync(`${dir}/routes`, "utf8"));
    const config = render(options, routes, await dashboard(), steel);
    writeFileSync(`${dir}/Caddyfile`, config, { mode: 0o600, flag: "wx" });
    start(
      "caddy",
      ["run", "--config", `${dir}/Caddyfile`, "--adapter", "caddyfile"],
      "Connect preview routes",
    ).then(() => fail(new Error("Preview router stopped.")), fail);
    await waitFor("ready");
    await waitForRoute(options, signal);
    clearTimeout(timeout);
    if (steel) {
      browser = await launchSteel(options, routes.certificates, dir, start, fail, signal);
      await waitForRoute(options, AbortSignal.any([signal, AbortSignal.timeout(15000)]), browser);
    }
    ready.listen(Number(port), "127.0.0.1");
    await once(ready, "listening", { signal });
    console.log(
      steel
        ? "Open Live Preview from Environments."
        : "Commerce is ready. Open Aspire Dashboard from Environments.",
    );
    signal.throwIfAborted();
    await once(signal, "abort");
    signal.throwIfAborted();
  } catch (error) {
    if (signal.aborted) throw signal.reason;
    throw error;
  } finally {
    ready.close();
    stop();
    const pending = [...children].map(async (child) => {
      const done = once(child, "exit").catch(() => {});
      child.stdin?.end();
      child.kill("SIGTERM");
      const kill = setTimeout(() => child.kill("SIGKILL"), 8000);
      await done;
      clearTimeout(kill);
    });
    await Promise.all(pending);
    if (browser) clearSteel(browser);
    rmSync(dir, { recursive: true, force: true });
    slot.close();
  }
}

async function waitForRoute({ entry, port, host }, signal, browser) {
  // A stale socket file is not proof that this launch owns a working route.
  while (true) {
    signal.throwIfAborted();
    const connected = await new Promise((done) => {
      const probe = request(
        {
          socketPath: `${shared}/${browser ? "browser" : "entry"}-${port}.sock`,
          headers: { Host: entry },
          path: browser ? `/${port}/browser/${browser}` : `/${port}/`,
          signal,
        },
        (response) => {
          if (browser) {
            let html = "";
            response.setEncoding("utf8");
            response.on("data", (chunk) => {
              html += chunk;
            });
            response.on("end", () =>
              done(
                response.statusCode === 200 &&
                  html.includes(`wss://${entry}/${port}/v1/sessions/cast/${browser}`),
              ),
            );
            response.on("error", () => done(false));
            return;
          }
          response.resume();
          done(
            response.statusCode === 302 &&
              response.headers.location === `https://${host("aspire")}/__preview/login`,
          );
        },
      );
      probe.setTimeout(2000, () => probe.destroy());
      probe.on("error", () => done(false));
      probe.end();
    });
    if (connected) return;
    await delay(200, undefined, { signal });
  }
}

if (import.meta.main)
  launch().catch((error) => {
    if (error.name === "AbortError") return;
    // Never print raw command stderr or a URL supplied by the dashboard.
    console.error(
      error.constructor === Error && !error.cmd && !error.code
        ? error.message
        : "Preview stopped. Check local worker prerequisites.",
    );
    process.exitCode = 1;
  });
