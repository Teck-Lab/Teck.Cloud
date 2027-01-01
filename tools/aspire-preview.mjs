import { execFile, spawn } from "node:child_process";
import { once } from "node:events";
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createServer, request } from "node:http";
import { createServer as lock } from "node:net";
import { homedir } from "node:os";
import { resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { promisify } from "node:util";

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
  const warp = domain === "dev.tecklab.dk" && typeof id === "string" && /^[a-f0-9]{16}$/.test(id);
  if (
    !/^[1-9]\d{3,4}$/.test(port) ||
    Number(port) > 65535 ||
    (!warp && (domain !== "tecklab.dk" || ![1, 2].includes(id)))
  ) {
    throw new Error("Expected the configured remote worker and an allocated Multica port.");
  }
  return { id, port, warp, host: (name) => `${name}-${id}.${domain}`, entry: `preview.${domain}` };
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
export function render({ id, port, host, entry, warp }, routes, dashboard) {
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
 ${
   warp
     ? `bind unix//run/teck-preview/warp-${id}.sock|0660`
     : `bind unix//run/teck-preview/entry-${port}.sock|0660 unix//run/teck-preview/slot-${id}.sock|0660
 @open {
   host ${entry}
   path /${port}/
 }`
 }
 @dashboard host ${host("aspire")}
 @auth host ${host("auth")}
 @store host ${host("store")}
 @admin host ${host("admin")}
 @customer host ${host("api")}
 @staff host ${host("admin-api")}
 ${
   warp
     ? ""
     : `handle @open {
   redir https://${host("aspire")}/__preview/login 302
 }`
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
${
  warp
    ? ""
    : `https://${host("auth")} {
 bind 127.0.0.${id + 1}
 tls ${dir}/preview.crt ${dir}/preview.key
 ${auth}
}`
}\n`;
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

// The supervisor fixes the staff sign-in mode; inherited shell values cannot override it.
export function launchEnvironment(control, source = process.env) {
  const env = { ...source };
  if (control) {
    delete env.Commerce__RequireMfa;
    if (control.requireMfa) env.Commerce__RequireMfa = "true";
  }
  return env;
}

// Keep raw logs and dashboard credentials out of Multica.
export async function launch(control) {
  const { MULTICA_PORT: port, TECK_PREVIEW_DOMAIN: domain } = process.env;
  if (!control && (process.argv.length > 2 || process.env.TECK_WARP_ENABLED === "1"))
    throw new Error("Use a declared private Commerce environment.");
  const remote = !control || control.remote;
  if (remote && (process.platform !== "linux" || !existsSync(shared)))
    throw new Error("Run this environment on the full remote worker.");
  const slot = control ?? (await reserve());
  const dir = control?.dir ?? mkdtempSync("/tmp/teck-preview-");
  const env = launchEnvironment(control);
  if (control) env.TECK_COMMERCE_CONTROL = dir;
  if (remote) {
    env.SSL_CERT_DIR = previewCertDirs(homedir(), process.env.SSL_CERT_DIR);
    delete env.TECK_PREVIEW_IMAGE;
    env.TECK_PREVIEW_RUN = dir;
    env.TECK_PREVIEW_SLOT = String(slot.id);
    // Keep the theme cache stable across launches of one checkout. Browser origins rotate.
    if (control) env.TECK_PREVIEW_IMAGE = control.imageId;
  }
  const children = new Set();
  const lifecycle = control?.lifecycle ?? new AbortController();
  const { signal } = lifecycle;
  const stop = () => lifecycle.abort();
  process.once("SIGTERM", stop);
  process.once("SIGINT", stop);
  function start(command, args, stage) {
    signal.throwIfAborted();
    if (control) control.report(stage);
    else console.log(stage);
    const child = spawn(command, args, {
      env,
      stdio: "ignore",
    });
    children.add(child);
    const terminate = () => child.kill("SIGTERM");
    signal.addEventListener("abort", terminate, { once: true });
    const done = once(child, "exit")
      .then(([code]) => {
        if (code !== 0 && !signal.aborted) throw new Error(`${stage} failed (exit ${code}).`);
      })
      .finally(() => {
        signal.removeEventListener("abort", terminate);
        children.delete(child);
      });
    return done;
  }
  const fail = (error) => lifecycle.abort(error);
  const ready = createServer((request, response) => {
    response.writeHead(request.url === "/ready" ? 200 : 503);
    response.end();
  });
  try {
    const options = remote ? preview(port, control ? "dev.tecklab.dk" : domain, slot.id) : null;
    if (await dashboard())
      throw new Error("This checkout already has an AppHost. Reuse its environment.");
    if (remote) {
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
    }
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
    if (remote) {
      await waitFor("routes");
      const routes = JSON.parse(readFileSync(`${dir}/routes`, "utf8"));
      const config = render(options, routes, await dashboard());
      writeFileSync(`${dir}/Caddyfile`, config, { mode: 0o600, flag: "wx" });
      start(
        "caddy",
        ["run", "--config", `${dir}/Caddyfile`, "--adapter", "caddyfile"],
        "Connect preview routes",
      ).then(() => fail(new Error("Preview router stopped.")), fail);
      await waitFor("ready");
      if (control) {
        // Check the real wildcard TLS certificate and the dynamic route from inside the worker.
        while (true) {
          signal.throwIfAborted();
          const response = await fetch(
            `https://${options.host("auth")}/realms/commerce-admin/.well-known/openid-configuration`,
            {
              signal: AbortSignal.any([signal, AbortSignal.timeout(5000)]),
              redirect: "manual",
            },
          ).catch(() => null);
          await response?.body?.cancel();
          if (response?.ok) break;
          await delay(500, undefined, { signal });
        }
      } else await waitForRoute(options, signal);
    }
    if (control) {
      await waitFor("backend.ready");
      control.ready();
    } else {
      ready.listen(Number(port), "127.0.0.1");
      await once(ready, "listening", { signal });
      console.log("Commerce is ready. Open Aspire Dashboard from Environments.");
    }
    clearTimeout(timeout);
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
      const kill = setTimeout(() => child.kill("SIGKILL"), 8000);
      await done;
      clearTimeout(kill);
    });
    await Promise.all(pending);
    if (!control) {
      rmSync(dir, { recursive: true, force: true });
      slot.close();
    } else if (remote) {
      rmSync(`${shared}/warp-${slot.id}.sock`, { force: true });
    }
  }
}

async function waitForRoute({ entry, port, host }, signal) {
  // A stale socket file is not proof that this launch owns a working route.
  while (true) {
    signal.throwIfAborted();
    const connected = await new Promise((done) => {
      const probe = request(
        {
          socketPath: `${shared}/entry-${port}.sock`,
          headers: { Host: entry },
          path: `/${port}/`,
          signal,
        },
        (response) => {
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
