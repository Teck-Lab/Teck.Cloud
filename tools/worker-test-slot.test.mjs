import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { setTimeout as delay } from "node:timers/promises";
import { dotnet } from "./coverage-process.mjs";
import { acquireWorkerTestSlot } from "./worker-test-slot.mjs";

const linux = { skip: process.platform !== "linux", timeout: 10000 };

test("unconfigured and nested workloads keep their existing execution path", async () => {
  const { signal } = new AbortController();
  assert.equal(await acquireWorkerTestSlot(signal, {}), undefined);
  assert.equal(
    await acquireWorkerTestSlot(signal, {
      TECK_HEAVY_TEST_LOCK: "/unused",
      TECK_HEAVY_TEST_HELD: "1",
    }),
    undefined,
  );
  await assert.rejects(
    acquireWorkerTestSlot(signal, { TECK_HEAVY_TEST_LOCK: "relative" }),
    /absolute/,
  );
});

function worker(t) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "worker-test-"));
  const file = path.join(root, "slot");
  const original = process.env;
  process.env = { ...original, PATH: `${root}:${original.PATH}`, TECK_HEAVY_TEST_LOCK: file };
  delete process.env.TECK_HEAVY_TEST_HELD;
  t.after(() => {
    process.env = original;
    fs.rmSync(root, { force: true, recursive: true });
  });
  fs.writeFileSync(
    path.join(root, "dotnet"),
    `#!/bin/sh
case "$1" in
  unit) test -z "$TECK_HEAVY_TEST_HELD" ;;
  heavy) test "$TECK_HEAVY_TEST_HELD" = 1 || exit 2
         flock -n -E 75 "$TECK_HEAVY_TEST_LOCK" true
         test $? = 75 ;;
  fail) exit 9 ;;
  hang) exec sleep 15 ;;
esac
`,
    { mode: 0o700 },
  );
  return () => spawnSync("flock", ["-n", "-E", "75", file, "true"]).status;
}

test(
  "integration waits outside its deadline while unit tests run immediately",
  linux,
  async (t) => {
    const probe = worker(t);
    const { signal } = new AbortController();
    const release = await acquireWorkerTestSlot(signal);
    assert.equal(probe(), 75);
    const waiting = dotnet(["heavy"], signal, { project: "tests/integration/a", timeout: 300 });
    await dotnet(["unit"], signal, { project: "tests/unit/b", timeout: 2000 });
    await delay(450);
    release();
    await waiting;
    assert.equal(probe(), 0);
  },
);

test(
  "cancelled waiters never release another owner's lock or launch the command",
  linux,
  async (t) => {
    const probe = worker(t);
    const owner = await acquireWorkerTestSlot(new AbortController().signal);
    const controller = new AbortController();
    const queued = dotnet(["fail"], controller.signal, { project: "tests/integration/a" });
    controller.abort();
    await assert.rejects(queued, { name: "AbortError" });
    assert.equal(probe(), 75);
    owner();
    assert.equal(probe(), 0);
  },
);

test("failures and deadlines propagate and release the slot", linux, async (t) => {
  const probe = worker(t);
  const { signal } = new AbortController();
  const options = { project: "tests/integration/a", timeout: 500 };
  await assert.rejects(dotnet(["fail"], signal, options), /exit 9/);
  assert.equal(probe(), 0);
  await assert.rejects(dotnet(["hang"], signal, options), /timeout/);
  assert.equal(probe(), 0);
});
