import assert from "node:assert/strict";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { parseDiscovery } from "../tests/e2e/web/Commerce.E2ETests/reporter.ts";
import { verifyCommerceResult } from "./verify-commerce-e2e-result.mjs";

const env = { GITHUB_RUN_ID: "123", GITHUB_RUN_ATTEMPT: "2", GITHUB_SHA: "e".repeat(40) };
const shared = {
  name: "shared",
  tier: "shared",
  status: "passed",
  durationMs: 2000,
  correlation: "cb0ddc5f-62f6-4d01-a8a0-4dff41099b30",
};
const dedicated = {
  ...shared,
  name: "dedicated",
  tier: "dedicated",
  correlation: "45efc760-63fe-4fd8-a9af-2f497247cf91",
};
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

test("only canonical loopback origins and isolated tier IDs cross the discovery channel", () => {
  const snapshot = {
    storefront: "http://127.0.0.1:3100",
    admin: "http://127.0.0.1:3101",
    keycloak: "https://127.0.0.1:8443",
    payment: "https://127.0.0.1:8444",
    tenants: { shared: shared.correlation, dedicated: dedicated.correlation },
    placements: {
      shared: "6d2cdf7f-e9cf-4047-83db-38773b28fead",
      dedicated: "11cf38a3-4f4a-42db-a19c-71b6c23bd7ca",
    },
  };
  assert.deepEqual(parseDiscovery(JSON.stringify(snapshot)), snapshot);
  for (const invalid of [
    { control: snapshot.admin },
    { storefront: "http://localhost:3100" },
    { storefront: "http://127.1:3100" },
    { storefront: "http://127.0.0.1:03100" },
    { admin: "http://127.0.0.1:0" },
    { admin: "http://127.0.0.1:65536" },
    { admin: "http://127.0.0.1" },
    { admin: `${snapshot.admin}/` },
    { keycloak: "https://user@127.0.0.1:8443" },
    { keycloak: "https://example.test:8443" },
    { keycloak: snapshot.storefront },
    { payment: snapshot.admin },
    { payment: `${snapshot.payment}?redirect` },
    { payment: `${snapshot.payment}#fragment` },
    { tenants: { ...snapshot.tenants, shared: snapshot.tenants.dedicated } },
    { tenants: { ...snapshot.tenants, extra: true } },
    { placements: { ...snapshot.placements, dedicated: snapshot.placements.shared } },
    { placements: { ...snapshot.placements, shared: snapshot.placements.shared.toUpperCase() } },
  ]) {
    assert.throws(() => parseDiscovery(JSON.stringify({ ...snapshot, ...invalid })));
  }
});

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
  credential: { cases: [shared, { ...dedicated, password: "redacted" }] },
  missingCorrelation: { cases: [{ ...shared, correlation: undefined }, dedicated] },
  unsafeCorrelation: { cases: [shared, { ...dedicated, correlation: "raw report" }] },
  unavailableCorrelation: { cases: [{ ...shared, correlation: "unavailable" }, dedicated] },
  uppercaseCorrelation: {
    cases: [{ ...shared, correlation: shared.correlation.toUpperCase() }, dedicated],
  },
  nonStringCorrelation: { cases: [{ ...shared, correlation: [shared.correlation] }, dedicated] },
  duplicateCorrelation: { cases: [shared, { ...dedicated, correlation: shared.correlation }] },
  malformed: { startedAt: "invalid" },
  wrongVersion: { schemaVersion: 2 },
})) {
  test(`rejects ${description} Commerce evidence`, (t) => {
    const file = fixture(t);
    writeFileSync(file, JSON.stringify({ ...good, ...invalid }));
    assert.throws(() => verifyCommerceResult(file, env));
  });
}
