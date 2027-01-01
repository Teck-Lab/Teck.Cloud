import { spawn } from "node:child_process";
import { createHash, randomBytes } from "node:crypto";
import { once } from "node:events";
import {
  chmodSync,
  existsSync,
  lstatSync,
  mkdtempSync,
  readFileSync,
  realpathSync,
  rmSync,
  unlinkSync,
  writeFileSync,
} from "node:fs";
import { createServer, get } from "node:http";
import { connect as connectNet, createServer as createNetServer } from "node:net";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import { createInterface } from "node:readline";
import { setTimeout as delay } from "node:timers/promises";
import { launch, preview } from "./aspire-preview.mjs";

const surfaces = ["backend", "admin", "storefront"];
const mfaHeader = "x-commerce-mfa-mode";
const port = process.env.MULTICA_PORT;
const remote = port !== undefined;
const checkout = createHash("sha256").update(realpathSync(".")).digest("hex").slice(0, 32);
const address =
  process.platform === "win32" ? `\\\\.\\pipe\\teck-${checkout}` : `\0teck-${checkout}`;

export function destination(name, id) {
  const { host } = preview("1000", "dev.tecklab.dk", id);
  if (!surfaces.includes(name)) throw new Error("Unknown Commerce environment.");
  if (name === "backend") return `https://${host("aspire")}/__preview/login`;
  return `https://${host(name === "admin" ? "admin" : "store")}/`;
}

async function probeEntrySocket(path) {
  return new Promise((resolve) => {
    const socket = connectNet(path);
    let settled = false;
    let timer;
    const finish = (value) => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      socket.destroy();
      resolve(value);
    };
    timer = setTimeout(() => finish("active"), 1000);
    socket.once("connect", () => finish("active"));
    socket.once("error", (error) =>
      finish(error.code === "ECONNREFUSED" ? "stale" : error.code === "ENOENT" ? "gone" : "active"),
    );
  });
}

async function prepareEntrySocket(path, probe) {
  let original;
  try {
    original = lstatSync(path, { bigint: true });
  } catch (error) {
    if (error.code === "ENOENT") return;
    throw error;
  }
  if (!original.isSocket()) throw new Error("Preview entry path is not a socket.");
  const state = await probe(path);
  if (state === "gone") return;
  if (state !== "stale") throw new Error("Preview entry socket is already in use.");
  let current;
  try {
    current = lstatSync(path, { bigint: true });
  } catch (error) {
    if (error.code === "ENOENT") return;
    throw error;
  }
  if (!current.isSocket() || current.dev !== original.dev || current.ino !== original.ino)
    throw new Error("Preview entry path changed during verification.");
  try {
    unlinkSync(path);
  } catch (error) {
    if (error.code !== "ENOENT") throw error;
  }
}

function listenEntryOwnership(address) {
  return new Promise((resolve, reject) => {
    const lock = createNetServer();
    const fail = (error) => {
      lock.removeListener("listening", ready);
      reject(error);
    };
    const ready = () => {
      lock.removeListener("error", fail);
      resolve(lock);
    };
    lock.once("error", fail);
    lock.once("listening", ready);
    lock.listen(address);
  });
}

async function acquireEntryOwnership(path, timeout = 5000) {
  const address = `\0teck-preview-entry-${basename(path)}`;
  const deadline = Date.now() + timeout;
  while (true) {
    try {
      const lock = await listenEntryOwnership(address);
      return () => new Promise((resolve) => lock.close(() => resolve()));
    } catch (error) {
      if (error.code !== "EADDRINUSE") throw error;
      if (Date.now() >= deadline) throw new Error("Preview entry socket is already in use.");
      await delay(25);
    }
  }
}

export async function openEntrySocket(
  path,
  server,
  { probe = probeEntrySocket, timeout = 5000 } = {},
) {
  const release = await acquireEntryOwnership(path, timeout);
  try {
    await prepareEntrySocket(path, probe);
    server.listen(path);
    await once(server, "listening");
  } finally {
    await release();
  }
}

// Every foreground command holds one connection. Closing the last connection
// releases its pair, or the whole AppHost if no environment still needs it.
export async function supervise(socketPath, run = launch) {
  const lifecycle = new AbortController();
  const id = randomBytes(8).toString("hex");
  const clients = new Map();
  const dir = mkdtempSync(join(remote ? "/tmp" : tmpdir(), "teck-preview-"));
  const file = (name, state) => join(dir, `${name}.${state}`);
  let ready = false;
  let running;
  let mfaMode = null;
  const control = {
    lifecycle,
    dir,
    remote,
    id,
    imageId: checkout.slice(0, 16),
    ready: () => {
      ready = true;
    },
    report: (stage) => {
      for (const response of clients.keys()) response.write(`${stage}\n`);
    },
  };
  const server = createServer((request, response) => {
    const name = request.url.slice(1);
    const requested = request.headers[mfaHeader];
    const modeValid =
      name === "admin"
        ? requested === "required" || requested === "password-only"
        : requested === undefined;
    if (
      !surfaces.includes(name) ||
      request.headers.mode !== (remote ? "remote" : "local") ||
      lifecycle.signal.aborted
    ) {
      response.writeHead(409).end();
      return;
    }
    if (!modeValid) {
      response.writeHead(400).end();
      return;
    }
    if (
      name === "admin" &&
      mfaMode !== null &&
      requested !== (mfaMode ? "required" : "password-only")
    ) {
      response
        .writeHead(409, {
          "Content-Type": "text/plain",
          [mfaHeader]: mfaMode ? "required" : "password-only",
        })
        .end("MFA mode mismatch.");
      return;
    }
    response.writeHead(200, { "Content-Type": "text/plain", Connection: "close" });
    response.flushHeaders();
    clients.set(response, name);
    if (name !== "backend") writeFileSync(file(name, "want"), "");
    response.once("close", () => {
      clients.delete(response);
      if (![...clients.values()].includes(name)) rmSync(file(name, "want"), { force: true });
      if (!clients.size) lifecycle.abort();
    });
    if (!running) {
      if (name === "admin") mfaMode = requested === "required";
      if (mfaMode === null) mfaMode = false;
      control.requireMfa = mfaMode;
      running = run(control)
        .catch((error) => {
          if (error.name !== "AbortError")
            control.report("Commerce startup failed. Check the worker and AppHost prerequisites.");
        })
        .finally(() => lifecycle.abort());
    }
  });
  const announced = new WeakSet();
  const poll = setInterval(() => {
    for (const [response, name] of clients) {
      if (existsSync(file(name, "failed"))) {
        response.end(`Failed to start ${name}.\n`);
      } else if (ready && !announced.has(response) && existsSync(file(name, "ready"))) {
        const url = remote
          ? destination(name, id)
          : name === "backend"
            ? "Aspire dashboard available via aspire ps"
            : readFileSync(file(name, "ready"), "utf8");
        announced.add(response);
        response.write(`READY ${url}\n`);
      }
    }
  }, 250);
  const idle = setTimeout(() => {
    if (!running) lifecycle.abort();
  }, 15000);
  try {
    server.listen(socketPath);
    await once(server, "listening");
    await once(lifecycle.signal, "abort");
  } catch (error) {
    // Two environments may have raced to start the same checkout.
    if (error.code !== "EADDRINUSE") throw error;
  } finally {
    clearInterval(poll);
    clearTimeout(idle);
    for (const response of clients.keys()) response.end();
    await running;
    server.close();
    rmSync(dir, { recursive: true, force: true });
  }
}

export async function connect(socketPath, name, { requireMfa = false } = {}) {
  if (requireMfa && name !== "admin") throw new Error("MFA opt-in is only available for Admin.");
  const request = get({
    socketPath,
    path: `/${name}`,
    agent: false,
    headers: {
      mode: remote ? "remote" : "local",
      ...(name === "admin" ? { [mfaHeader]: requireMfa ? "required" : "password-only" } : {}),
    },
  });
  const [response] = await once(request, "response");
  if (response.statusCode !== 200) {
    const existing = response.headers[mfaHeader];
    response.resume();
    if (response.statusCode === 409 && existing === "required")
      throw new Error(
        "This checkout is already running an MFA-required preview. Stop all Commerce environments sharing it before starting a password-only preview.",
      );
    if (response.statusCode === 409 && existing === "password-only")
      throw new Error(
        "This checkout is already running a password-only preview. Stop all Commerce environments sharing it and start Admin (MFA) first.",
      );
    throw new Error("A different environment already owns this checkout.");
  }
  return response;
}

async function attach(name, requireMfa) {
  for (let attempt = 0; attempt < 100; attempt++) {
    try {
      return await connect(address, name, { requireMfa });
    } catch (error) {
      if (!["ENOENT", "ECONNREFUSED"].includes(error.code)) throw error;
      if (attempt === 0) {
        const child = spawn(process.execPath, [import.meta.filename, "--supervise"], {
          detached: true,
          windowsHide: true,
          stdio: "ignore",
        });
        child.unref();
      }
      await delay(100);
    }
  }
  throw new Error("Unable to start Commerce for this checkout.");
}

async function client(name, requireMfa = false) {
  if (!surfaces.includes(name)) throw new Error("Choose backend, admin or storefront.");
  if (requireMfa && name !== "admin") throw new Error("MFA opt-in is only available for Admin.");
  if (remote) {
    if (process.env.TECK_WARP_ENABLED !== "1" || process.env.TECK_PREVIEW_DOMAIN !== "tecklab.dk")
      throw new Error("Private review requires a WARP-enabled worker.");
    preview(port, "dev.tecklab.dk", "0000000000000000");
  }
  const response = await attach(name, requireMfa);
  const lines = createInterface({ input: response });
  const stop = () => {
    lines.close();
    response.destroy();
  };
  process.once("SIGINT", stop);
  process.once("SIGTERM", stop);
  const timeout = setTimeout(() => {
    console.error("Timed out waiting for Commerce.");
    process.exitCode = 1;
    stop();
  }, 1200000);
  const entry = createServer();
  const health = createServer((request, reply) =>
    reply.writeHead(request.url === "/ready" ? 200 : 503).end(),
  );
  try {
    for await (const line of lines) {
      if (!line.startsWith("READY ")) {
        console.log(line);
        continue;
      }
      clearTimeout(timeout);
      const location = line.slice(6);
      if (!remote) {
        console.log(location);
        continue;
      }
      const path = `/run/teck-preview/open-${port}.sock`;
      entry.on("request", (request, reply) => {
        if (
          request.headers.host !== `open-${port}.dev.tecklab.dk` ||
          request.url !== "/" ||
          request.method !== "GET"
        )
          return reply.writeHead(404).end();
        reply.writeHead(302, { Location: location, "Cache-Control": "no-store" }).end();
      });
      await openEntrySocket(path, entry);
      chmodSync(path, 0o660);
      health.listen(Number(port), "127.0.0.1");
      await once(health, "listening");
      console.log("Ready. Use the private Multica sidebar link.");
    }
    if (!response.destroyed || response.complete) throw new Error("Commerce stopped.");
  } finally {
    clearTimeout(timeout);
    health.close();
    entry.close();
    response.destroy();
  }
}

if (import.meta.main) {
  const [argument, ...flags] = process.argv.slice(2);
  const unsupported = flags.some((flag) => flag !== "--mfa");
  const result =
    argument === "--supervise"
      ? supervise(address)
      : unsupported
        ? Promise.reject(
            new Error("Choose backend, admin or storefront; only Admin accepts --mfa."),
          )
        : client(argument, flags.includes("--mfa"));
  result.catch((error) => {
    console.error(error.code ? "Commerce environment unavailable." : error.message);
    process.exitCode = 1;
  });
}
