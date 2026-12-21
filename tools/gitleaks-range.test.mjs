import assert from "node:assert/strict";
import test from "node:test";
import { gitleaksRange } from "./gitleaks-range.mjs";

const base = "a".repeat(40);
const head = "b".repeat(40);
const zero = "0".repeat(40);

test("PRs scan the actual head relative to the target, including integration targets", () => {
  const pull_request = {
    base: { sha: base },
    head: { sha: head },
    merge_commit_sha: "c".repeat(40),
  };
  assert.equal(gitleaksRange("pull_request", { pull_request }), `${base}..${head}`);
});

test("queues scan all commits between the group base and the synthetic head", () => {
  const merge_group = { base_sha: base, head_sha: head };
  assert.equal(gitleaksRange("merge_group", { merge_group }), `${base}..${head}`);
  assert.throws(() => gitleaksRange("merge_group", {}));
  assert.throws(() =>
    gitleaksRange("merge_group", { merge_group: { ...merge_group, head_sha: zero } }),
  );
});

test("pushes scan all incoming commits, or the new branch history on creation", () => {
  assert.equal(gitleaksRange("push", { before: base, after: head }), `${base}..${head}`);
  assert.equal(gitleaksRange("push", { before: zero, after: head }), head);
});

test("weekly and manual audits scan all refs", () => {
  for (const event of ["schedule", "workflow_dispatch"]) {
    assert.equal(gitleaksRange(event, {}), "--all");
  }
});

test("missing and invalid revisions cannot silently change scan scope", () => {
  assert.throws(() => gitleaksRange("pull_request", {}));
  assert.throws(() => gitleaksRange("push", { before: base, after: zero }));
  assert.throws(() => gitleaksRange("push", { before: "--all", after: head }));
  assert.throws(() => gitleaksRange("other", {}));
});
