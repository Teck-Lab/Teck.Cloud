import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import { existsSync, lstatSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { createServer } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { connect, destination, openEntrySocket, supervise } from "./commerce-dev.mjs";

const socketPath = (suffix) => {
  const name = `commerce-${suffix}-${process.pid}`;
  return process.platform === "win32" ? `\\\\.\\pipe\\${name}` : `\0${name}`;
};

async function closeServer(server) {
  if (!server.listening) return;
  await new Promise((resolve) => server.close(resolve));
}

async function createStaleSocket(path) {
  const child = spawn(
    process.execPath,
    [
      "-e",
      "const net=require('node:net');const s=net.createServer();s.listen(process.argv[1],()=>console.log('READY'));",
      path,
    ],
    { stdio: ["ignore", "pipe", "inherit"] },
  );
  try {
    const [output] = await once(child.stdout, "data");
    assert.match(output.toString(), /READY/);
  } finally {
    if (child.exitCode === null) {
      child.kill("SIGKILL");
      await once(child, "exit");
    }
  }
}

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

test("preview entry sockets are replaced only after proving an old listener is gone", {
  skip: process.platform === "win32",
  timeout: 8000,
}, async () => {
  const path = join(tmpdir(), `commerce-entry-${process.pid}-${Date.now()}.sock`);
  const entry = createServer((socket) => socket.end());
  const active = createServer((socket) => socket.end());
  try {
    await createStaleSocket(path);
    assert.equal(lstatSync(path).isSocket(), true);

    await openEntrySocket(path, entry);
    assert.equal(entry.listening, true);
    assert.equal(lstatSync(path).isSocket(), true);

    await assert.rejects(openEntrySocket(path, active), /already in use/);
    assert.equal(active.listening, false);
    assert.equal(lstatSync(path).isSocket(), true);

    await closeServer(entry);
    rmSync(path, { force: true });
    writeFileSync(path, "not a socket");
    await assert.rejects(openEntrySocket(path, createServer()), /not a socket/);
    assert.equal(readFileSync(path, "utf8"), "not a socket");
  } finally {
    await closeServer(entry);
    await closeServer(active);
    rmSync(path, { force: true });
  }
});

test("preview entry sockets are not unlinked if the path changes during probing", {
  skip: process.platform === "win32",
  timeout: 8000,
}, async () => {
  const path = join(tmpdir(), `commerce-entry-race-${process.pid}-${Date.now()}.sock`);
  const gone = createServer((socket) => socket.end());
  const replaced = createServer((socket) => socket.end());
  try {
    await createStaleSocket(path);
    await assert.rejects(openEntrySocket(path, gone, { probe: async () => "gone" }), /EADDRINUSE/);
    assert.equal(lstatSync(path).isSocket(), true);

    await assert.rejects(
      openEntrySocket(path, replaced, {
        probe: async () => {
          rmSync(path);
          writeFileSync(path, "replacement");
          return "stale";
        },
      }),
      /changed during verification/,
    );
    assert.equal(readFileSync(path, "utf8"), "replacement");
  } finally {
    await closeServer(gone);
    await closeServer(replaced);
    rmSync(path, { force: true });
  }
});

test("competing preview entry owners serialize cleanup and binding", {
  skip: process.platform === "win32",
  timeout: 8000,
}, async () => {
  const path = join(tmpdir(), `commerce-entry-lock-${process.pid}-${Date.now()}.sock`);
  const first = createServer((socket) => socket.end());
  const second = createServer((socket) => socket.end());
  let releaseFirst;
  const hold = new Promise((resolve) => {
    releaseFirst = resolve;
  });
  let markEntered;
  const entered = new Promise((resolve) => {
    markEntered = resolve;
  });
  let firstTask;
  try {
    await createStaleSocket(path);
    firstTask = openEntrySocket(path, first, {
      probe: async () => {
        markEntered();
        await hold;
        return "stale";
      },
    });
    await entered;
    let secondProbed = false;
    let secondSettled = false;
    const secondTask = openEntrySocket(path, second, {
      probe: async () => {
        secondProbed = true;
        return "active";
      },
    });
    secondTask.then(
      () => {
        secondSettled = true;
      },
      () => {
        secondSettled = true;
      },
    );
    await delay(80);
    assert.equal(secondProbed, false);
    assert.equal(secondSettled, false);
    assert.equal(first.listening, false);

    releaseFirst();
    await firstTask;
    firstTask = undefined;
    assert.equal(first.listening, true);
    const bound = lstatSync(path, { bigint: true });
    assert.ok(bound.isSocket());

    await assert.rejects(secondTask, /already in use/);
    assert.equal(secondProbed, true);
    assert.equal(secondSettled, true);
    assert.equal(second.listening, false);
    const current = lstatSync(path, { bigint: true });
    assert.ok(current.isSocket());
    assert.equal(current.ino, bound.ino);
  } finally {
    releaseFirst?.();
    if (firstTask) await firstTask.catch(() => {});
    await closeServer(first);
    await closeServer(second);
    rmSync(path, { force: true });
  }
});
