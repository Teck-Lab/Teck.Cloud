import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const clusterTest = "Kind.E2ETests.ClusterTests.ClusterRunsManifestAndCleansUp";

export function verifyKindResult({ results }) {
  const { tests, summary } = results ?? {};
  assert(Array.isArray(tests) && tests.length > 0, "Missing or empty KIND test results");
  assert(
    summary?.tests === tests.length &&
      summary.passed === tests.length &&
      summary.failed === 0 &&
      summary.skipped === 0,
    "KIND summary must account for every test as passed",
  );
  let found = false;
  for (const test of tests) {
    assert(typeof test?.name === "string" && test.status === "passed", "Invalid KIND test result");
    if (test.name === clusterTest) found = true;
  }
  assert(found, `Missing passing result for ${clusterTest}`);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  assert.equal(process.argv[2], "result", "Usage: node tools/merged-kind.mjs result");
  const temp = process.env.RUNNER_TEMP;
  assert(temp && path.isAbsolute(temp), "RUNNER_TEMP must be an absolute path");
  const report = path.join(temp, "kind-results", "tests.json");
  verifyKindResult(JSON.parse(fs.readFileSync(report, "utf8")));
}
