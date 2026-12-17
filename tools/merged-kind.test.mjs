import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { verifyKindResult } from "./merged-kind.mjs";

const cluster = {
  name: "Kind.E2ETests.ClusterTests.ClusterRunsManifestAndCleansUp",
  status: "passed",
};
const other = { name: "Other", status: "passed" };

function report(tests, summary) {
  return {
    results: {
      tests,
      summary: { tests: tests.length, passed: tests.length, failed: 0, skipped: 0, ...summary },
    },
  };
}

test("requires the named cluster test among all passing results", () => {
  verifyKindResult(report([cluster]));
  verifyKindResult(report([other, cluster]));
  for (const tests of [[], [other], [{ ...cluster, name: `${cluster.name}Other` }]]) {
    assert.throws(() => verifyKindResult(report(tests)));
  }
  for (const status of ["skipped", "failed"]) {
    assert.throws(() => verifyKindResult(report([{ ...cluster, status }, other])));
    assert.throws(() => verifyKindResult(report([cluster, { ...other, status }])));
  }
});

test("rejects malformed reports and test entries even with a passing summary", () => {
  const { summary } = report([cluster]).results;
  for (const input of [
    null,
    [],
    {},
    { results: null },
    { results: { summary } },
    { results: { summary, tests: cluster } },
    { results: { tests: [cluster] } },
    { results: { tests: [cluster], summary: null } },
  ]) {
    assert.throws(() => verifyKindResult(input));
  }
  for (const item of [null, [], "test", {}, { name: "Other" }, { ...other, name: 1 }]) {
    assert.throws(() => verifyKindResult(report([cluster, item])));
  }
});

test("requires numeric summary counts consistent with every test", () => {
  for (const [field, count] of Object.entries(report([cluster]).results.summary)) {
    for (const value of [undefined, String(count), count + 1]) {
      assert.throws(() => verifyKindResult(report([cluster], { [field]: value })), field);
    }
  }
});

test("result CLI fails closed unless the runner's CTRF file proves cluster success", (t) => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "kind-result-"));
  t.after(() => fs.rmSync(dir, { recursive: true, force: true }));
  const script = fileURLToPath(new URL("./merged-kind.mjs", import.meta.url));
  const run = (args, temp, expected) => {
    const result = spawnSync(process.execPath, [script, ...args], {
      cwd: dir,
      env: { ...process.env, RUNNER_TEMP: temp },
      encoding: "utf8",
    });
    assert.equal(result.status, expected, result.stderr);
  };
  const results = path.join(dir, "kind-results");
  fs.mkdirSync(results);
  const file = path.join(results, "tests.json");
  run(["result"], dir, 1);
  for (const text of [
    "not JSON",
    "{}",
    JSON.stringify(report([])),
    JSON.stringify(report([other])),
    JSON.stringify(report([{ ...cluster, status: "skipped" }], { passed: 0, skipped: 1 })),
    JSON.stringify(report([{ ...cluster, status: "failed" }], { passed: 0, failed: 1 })),
  ]) {
    fs.writeFileSync(file, text);
    run(["result"], dir, 1);
  }
  fs.writeFileSync(file, JSON.stringify(report([cluster])));
  run(["result"], dir, 0);
  for (const temp of [undefined, "", "."]) run(["result"], temp, 1);
  run([], dir, 1);
  run(["unknown"], dir, 1);
});
