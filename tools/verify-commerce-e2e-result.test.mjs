import assert from "node:assert/strict";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { verifyCommerceResult } from "./verify-commerce-e2e-result.mjs";

const env = { GITHUB_RUN_ID: "123", GITHUB_RUN_ATTEMPT: "2", GITHUB_SHA: "e".repeat(40) };
const shared = { name: "shared", tier: "shared", status: "passed", durationMs: 2000 };
const dedicated = { ...shared, name: "dedicated", tier: "dedicated" };
const good = {
  schemaVersion: 1,
  checkoutSha: env.GITHUB_SHA,
  runId: "123-2",
  startedAt: "2026-01-01T10:00:00Z",
  finishedAt: "2026-01-01T10:01:00Z",
  total: 2,
  passed: 2,
  failed: 0,
  skipped: 0,
  cases: [shared, dedicated],
};

function fixture(t) {
  const directory = mkdtempSync(join(tmpdir(), "commerce-result-"));
  t.after(() => rmSync(directory, { recursive: true, force: true }));
  return join(directory, "result.json");
}

test("requires a current checkout and both named Commerce passes", (t) => {
  const file = fixture(t);
  writeFileSync(file, JSON.stringify(good));
  verifyCommerceResult(file, env);
  assert.throws(() => verifyCommerceResult(file, { ...env, GITHUB_SHA: "b".repeat(40) }));
  assert.throws(() => verifyCommerceResult(file, { ...env, GITHUB_RUN_ATTEMPT: "3" }));
});

test("missing and malformed results are not acceptance", (t) => {
  const file = fixture(t);
  assert.throws(() => verifyCommerceResult(file, env));
  writeFileSync(file, "{");
  assert.throws(() => verifyCommerceResult(file, env));
});

for (const [description, invalid] of Object.entries({
  zero: { total: 0, passed: 0, cases: [] },
  partial: { cases: [shared] },
  duplicate: { cases: [shared, shared] },
  extra: { cases: [shared, dedicated, shared] },
  mislabeled: { cases: [shared, { ...dedicated, tier: "shared" }] },
  skipped: { cases: [{ ...shared, status: "skipped" }, dedicated] },
  failed: { cases: [shared, { ...dedicated, status: "failed" }] },
  inconsistent: { failed: 1 },
  missingSha: { checkoutSha: undefined },
  unsafe: { cases: [{ ...shared, error: "raw report" }, dedicated] },
  malformed: { startedAt: "invalid" },
  wrongVersion: { schemaVersion: 2 },
})) {
  test(`rejects ${description} Commerce evidence`, (t) => {
    const file = fixture(t);
    writeFileSync(file, JSON.stringify({ ...good, ...invalid }));
    assert.throws(() => verifyCommerceResult(file, env));
  });
}
