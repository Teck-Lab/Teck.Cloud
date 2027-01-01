import assert from "node:assert/strict";
import { once } from "node:events";
import { existsSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import { test } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { connect, destination, supervise } from "./commerce-dev.mjs";

const socketPath = (suffix) => {
  const name = `commerce-${suffix}-${process.pid}`;
  return process.platform === "win32" ? `\\\\.\\pipe\\${name}` : `\0${name}`;
};

test("the sidebar redirects only to declared surfaces of this run", () => {
  const id = "0123456789abcdef";
  assert.equal(destination("admin", id), `https://admin-${id}.dev.tecklab.dk/`);
  assert.equal(destination("storefront", id), `https://store-${id}.dev.tecklab.dk/`);
  assert.equal(destination("backend", id), `https://aspire-${id}.dev.tecklab.dk/__preview/login`);
  assert.throws(() => destination("api", id));
  assert.throws(() => destination("admin", "1"));
});

test("connections share the checkout until the final surface closes", {
  timeout: 8000,
}, async () => {
  const socket = socketPath("shared");
  const runs = [];
  const task = supervise(socket, async (control) => {
    runs.push(control);
    for (const surface of ["admin", "storefront", "backend"])
      writeFileSync(join(control.dir, `${surface}.ready`), "http://localhost:5000");
    control.ready();
    await once(control.lifecycle.signal, "abort");
  });
  const clients = await Promise.all(
    ["admin", "storefront", "admin", "backend"].map((surface) => connect(socket, surface)),
  );
  try {
    await Promise.all(
      clients.map(async (client) => {
        const [data] = await once(client, "data");
        assert.match(data.toString(), /^READY /);
      }),
    );
    assert.equal(runs.length, 1);
    const wanted = (surface) => existsSync(join(runs[0].dir, `${surface}.want`));
    assert.ok(wanted("admin") && wanted("storefront"));
    clients[0].destroy();
    clients[3].destroy();
    clients[1].destroy();
    for (let i = 0; i < 50 && wanted("storefront"); ++i) await delay(20);
    assert.ok(wanted("admin"));
    assert.ok(!wanted("storefront"));
    assert.ok(!runs[0].lifecycle.signal.aborted);
  } finally {
    for (const client of clients) client.destroy();
    await task;
  }
  assert.ok(!existsSync(runs[0].dir));
});

test("an MFA Admin run requires explicit opt-in and accepts neutral surfaces", {
  timeout: 8000,
}, async () => {
  const socket = socketPath("mfa");
  const runs = [];
  const task = supervise(socket, async (control) => {
    runs.push(control);
    writeFileSync(join(control.dir, "admin.ready"), "https://admin.example/");
    writeFileSync(join(control.dir, "backend.ready"), "ready");
    control.ready();
    await once(control.lifecycle.signal, "abort");
  });
  let admin;
  let backend;
  try {
    admin = await connect(socket, "admin", { requireMfa: true });
    backend = await connect(socket, "backend");
    const [adminData] = await once(admin, "data");
    const [backendData] = await once(backend, "data");
    assert.match(adminData.toString(), /^READY /);
    assert.match(backendData.toString(), /^READY /);
    assert.equal(runs.length, 1);
    assert.equal(runs[0].requireMfa, true);
    await assert.rejects(connect(socket, "admin"), /already running an MFA-required preview/);
    assert.equal(runs.length, 1);
  } finally {
    admin?.destroy();
    backend?.destroy();
    await task;
  }
});

test("a password-only run rejects MFA opt-in and does not restart", {
  timeout: 8000,
}, async () => {
  const socket = socketPath("password");
  const runs = [];
  const task = supervise(socket, async (control) => {
    runs.push(control);
    writeFileSync(join(control.dir, "admin.ready"), "https://admin.example/");
    writeFileSync(join(control.dir, "backend.ready"), "ready");
    control.ready();
    await once(control.lifecycle.signal, "abort");
  });
  let backend;
  let admin;
  try {
    backend = await connect(socket, "backend");
    const [backendData] = await once(backend, "data");
    assert.match(backendData.toString(), /^READY /);
    assert.equal(runs.length, 1);
    assert.equal(runs[0].requireMfa, false);
    await assert.rejects(
      connect(socket, "admin", { requireMfa: true }),
      /already running a password-only preview/,
    );
    admin = await connect(socket, "admin");
    const [adminData] = await once(admin, "data");
    assert.match(adminData.toString(), /^READY /);
    assert.equal(runs.length, 1);
  } finally {
    backend?.destroy();
    admin?.destroy();
    await task;
  }
});
