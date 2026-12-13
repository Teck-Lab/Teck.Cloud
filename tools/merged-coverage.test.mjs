import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { coverageArtifact, importReports, mergedRun } from "./merged-coverage.mjs";

const repo = "Teck-Lab/Teck.Cloud";
const sha = "a".repeat(40);
const tree = "b".repeat(40);

test("import only one raw report per project, excluding the PR summary and other files", (t) => {
  fs.mkdirSync(".artifacts", { recursive: true });
  const tmp = fs.mkdtempSync(path.join(".artifacts", "coverage-import-"));
  t.after(() => fs.rmSync(tmp, { recursive: true, force: true }));
  const source = path.join(tmp, "artifact");
  const project = path.join(source, "Orders.UnitTests");
  fs.mkdirSync(project, { recursive: true });
  fs.writeFileSync(path.join(source, "summary.json"), "untrusted");
  fs.writeFileSync(path.join(project, "script.js"), "untrusted");
  assert.throws(() => importReports(source, path.join(tmp, "empty")), /one raw/);
  fs.writeFileSync(path.join(project, "coverage.123.json"), "{}");
  const output = path.join(tmp, "valid");
  importReports(source, output);
  assert.deepEqual(fs.readdirSync(output), ["Orders.UnitTests"]);
  assert.deepEqual(fs.readdirSync(path.join(output, "Orders.UnitTests")), ["coverage.pr.json"]);
  fs.writeFileSync(path.join(project, "coverage.124.json"), "{}");
  assert.throws(() => importReports(source, path.join(tmp, "duplicate")), /one raw/);
});

const pr = {
  number: 59,
  merged_at: "2026-12-13T10:00:00Z",
  merge_commit_sha: sha,
  base: { ref: "main" },
  head: { sha: "c".repeat(40), repo: { full_name: repo } },
};
const run = {
  id: 123,
  head_sha: pr.head.sha,
  event: "pull_request",
  conclusion: "success",
  head_repository: { full_name: repo },
};

test("squash merges select only full reports for the same PR and tested tree", () => {
  const result = mergedRun(repo, sha, tree, [pr], () => [run]);
  assert.equal(result.id, run.id);
  assert.equal(result.name, coverageArtifact(pr.number, tree));
  assert.notEqual(result.name, coverageArtifact(pr.number, "d".repeat(40)));
  assert.notEqual(result.name, coverageArtifact(60, tree));
});

test("direct pushes, forks, child PRs and ambiguous merges require fresh coverage", () => {
  for (const pulls of [
    [],
    [pr, { ...pr, number: 60 }],
    [{ ...pr, merged_at: null }],
    [{ ...pr, merge_commit_sha: pr.head.sha }],
    [{ ...pr, base: { ref: "integration/parent" } }],
    [{ ...pr, head: { ...pr.head, repo: { full_name: "fork/Teck.Cloud" } } }],
  ]) {
    assert.equal(
      mergedRun(repo, sha, tree, pulls, () => [run]),
      null,
    );
  }
});

test("a stale, failed or unrelated run cannot supply coverage", () => {
  for (const invalid of [
    { conclusion: "failure" },
    { conclusion: null },
    { event: "push" },
    { head_sha: sha },
    { head_repository: null },
  ]) {
    assert.equal(
      mergedRun(repo, sha, tree, [pr], () => [{ ...run, ...invalid }]),
      null,
    );
  }
});
