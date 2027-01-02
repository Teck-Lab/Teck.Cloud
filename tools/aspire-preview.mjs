import { execFile, spawn } from "node:child_process";
import { once } from "node:events";
import { existsSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { homedir, tmpdir } from "node:os";
import { basename, dirname, resolve } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { promisify } from "node:util";

const exec = promisify(execFile);
const shared = "/run/teck-preview";
const project = resolve("src/aspire/Teck.Cloud.AppHost/Teck.Cloud.AppHost.csproj");

export function preview(port, domain, id) {
  if (
    !/^[1-9]\d{3,4}$/.test(port) ||
    Number(port) > 65535 ||
    domain !== "dev.tecklab.dk" ||
    typeof id !== "string" ||
    !/^[a-f0-9]{16}$/.test(id)
  ) {
    throw new Error("Expected the configured remote worker and an allocated Multica port.");
  }
  return { id, port, host: (name) => `${name}-${id}.${domain}` };
}

function hasUnsafeCertificateCharacter(value) {
  return [...value].some((character) => {
    const code = character.codePointAt(0);
    return ["`", "{", "}"].includes(character) || code < 0x20 || code === 0x7f;
  });
}

export function previewCertificateDirectory(directory, root = tmpdir()) {
  if (
    typeof directory !== "string" ||
    hasUnsafeCertificateCharacter(directory) ||
    resolve(directory) !== directory ||
    dirname(directory) !== resolve(root) ||
    !/^teck-commerce-[a-zA-Z0-9_-]+$/.test(basename(directory))
  ) {
    throw new Error("Invalid preview certificate path.");
  }
  return directory;
}

function caddyLiteral(value) {
  if (hasUnsafeCertificateCharacter(value)) throw new Error("Invalid preview certificate path.");
  return `\`${value}\``;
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
// the reviewer before the connector can reach the Unix socket.
export function render({ id, host }, routes, dashboard) {
  const url = new URL(dashboard);
  const dash = upstream(dashboard);
  const token = url.searchParams.get("t");
  if (url.pathname !== "/login" || !token || !/^[-a-zA-Z0-9._~+/=]+$/.test(token))
    throw new Error("Missing Aspire login URL.");
  const dir = previewCertificateDirectory(routes.certificates);
  const ca = caddyLiteral(`${dir}/ca.crt`);
  const proxy = (target, secure = true) => `reverse_proxy ${secure ? "https://" : ""}${target} {
   header_up -X-Forwarded-Prefix
   header_up X-Forwarded-Port 443
   header_up X-Forwarded-Proto https
   header_up X-Forwarded-Host {host}
   ${
     secure
       ? `header_up Host ${target}
   transport http {
     tls_trust_pool file ${ca}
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
 bind unix//run/teck-preview/warp-${id}.sock|0660
 @dashboard host ${host("aspire")}
 @auth host ${host("auth")}
 @store host ${host("store")}
 @admin host ${host("admin")}
 @customer host ${host("api")}
 @staff host ${host("admin-api")}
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
  if (!control) throw new Error("Use a declared private Commerce environment.");
  const { MULTICA_PORT: port } = process.env;
  const { dir, remote } = control;
  if (remote && (process.platform !== "linux" || !existsSync(shared)))
    throw new Error("Run this environment on the full remote worker.");
  const env = launchEnvironment(control);
  env.TECK_COMMERCE_CONTROL = dir;
  if (remote) {
    env.SSL_CERT_DIR = previewCertDirs(homedir(), process.env.SSL_CERT_DIR);
    delete env.TECK_PREVIEW_IMAGE;
    env.TECK_PREVIEW_RUN = dir;
    env.TECK_PREVIEW_ID = control.id;
    // Keep the theme cache stable across launches of one checkout. Browser origins rotate.
    env.TECK_PREVIEW_IMAGE = control.imageId;
  }
  const children = new Set();
  const { lifecycle } = control;
  const { signal } = lifecycle;
  const stop = () => lifecycle.abort();
  process.once("SIGTERM", stop);
  process.once("SIGINT", stop);
  function start(command, args, stage) {
    signal.throwIfAborted();
    control.report(stage);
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
  try {
    const options = remote ? preview(port, "dev.tecklab.dk", control.id) : null;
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
    }
    await waitFor("backend.ready");
    control.ready();
    clearTimeout(timeout);
    signal.throwIfAborted();
    await once(signal, "abort");
    signal.throwIfAborted();
  } catch (error) {
    if (signal.aborted) throw signal.reason;
    throw error;
  } finally {
    stop();
    const pending = [...children].map(async (child) => {
      const done = once(child, "exit").catch(() => {});
      const kill = setTimeout(() => child.kill("SIGKILL"), 8000);
      await done;
      clearTimeout(kill);
    });
    await Promise.all(pending);
    if (remote) rmSync(`${shared}/warp-${control.id}.sock`, { force: true });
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
