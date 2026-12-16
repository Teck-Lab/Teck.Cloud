import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import test from "node:test";
import {
  inputsFingerprint,
  materialReferences,
  readArchive,
  verifyKindResult,
  verifyMerge,
} from "./merged-kind.mjs";

const hash = (data) => createHash("sha256").update(data).digest("hex");
const repository = "Teck-Lab/Teck.Cloud";
const headSha = "a".repeat(40);
const baseSha = "b".repeat(40);
const testedSha = "c".repeat(40);
const testedTree = "d".repeat(40);
const sha = "e".repeat(40);
const workflow = ".github/workflows/ci.yml";
const runnerImage = "Linux-X64-ubuntu24-20261212.1.0";
const inputsSha256 = hash("inputs");
const now = Date.parse("2026-12-13T04:00:00Z");
const at = (hours) => new Date(now + hours * 3600000).toISOString();
const repo = { full_name: repository };
const success = { status: "completed", conclusion: "success" };
const context = {
  event: "push",
  ref: "refs/heads/main",
  repository,
  sha,
  testedTree,
  mode: "full",
  runnerImage,
};
const evidence = {
  schema: 1,
  repository,
  workflow,
  pullRequest: 37,
  headSha,
  baseSha,
  testedSha,
  testedTree,
  mode: "full",
  runId: 81,
  runAttempt: 2,
  runnerImage,
  inputsSha256,
  executed: true,
};

function fixture(data = JSON.stringify(evidence)) {
  const pulls = [
    {
      number: 37,
      merged_at: at(-1),
      merge_commit_sha: sha,
      head: { repo, sha: headSha },
      base: { repo, ref: "main", sha: baseSha },
    },
  ];
  const runs = [
    {
      ...success,
      id: 81,
      run_attempt: 2,
      path: workflow,
      head_sha: headSha,
      event: "pull_request",
      repository: repo,
      head_repository: repo,
      pull_requests: [{ number: 37, head: { sha: headSha }, base: { ref: "main", sha: baseSha } }],
    },
  ];
  const steps = [
    { ...success, name: "Selected Kubernetes E2E", number: 12 },
    { ...success, name: `Record KIND evidence for refs/pull/37/merge at ${testedSha}`, number: 13 },
    { ...success, name: `Upload KIND evidence ${hash(data)}`, number: 14 },
  ];
  const jobs = [
    {
      ...success,
      name: "Kubernetes E2E (full)",
      head_sha: headSha,
      run_id: 81,
      run_attempt: 2,
      started_at: at(-4),
      completed_at: at(-2),
      steps,
    },
  ];
  const commit = {
    sha: testedSha,
    tree: { sha: testedTree },
    parents: [{ sha: baseSha }, { sha: headSha }],
  };
  const artifacts = [
    {
      id: 59,
      name: `verification-kind-pr-37-${testedTree}-full-a2`,
      expired: false,
      created_at: at(-3),
      expires_at: at(160),
      size_in_bytes: 555,
      workflow_run: { id: 81, head_sha: headSha },
    },
  ];
  function api(resource) {
    return {
      [`commits/${sha}/pulls?per_page=100`]: pulls,
      [`actions/workflows/ci.yml/runs?event=pull_request&head_sha=${headSha}&per_page=100`]: {
        total_count: runs.length,
        workflow_runs: runs,
      },
      "actions/runs/81/attempts/2/jobs?per_page=100": { total_count: jobs.length, jobs },
      [`git/commits/${testedSha}`]: commit,
      "actions/runs/81/artifacts?per_page=100": { total_count: artifacts.length, artifacts },
    }[resource];
  }
  const verify = (changes, fingerprint = () => inputsSha256) =>
    verifyMerge({ ...context, ...changes }, api, () => Buffer.from(data), fingerprint, now);
  return { pulls, runs, steps, jobs, commit, artifacts, verify };
}

test("same-tree squash reuses full independently; absent sandbox must still run", () => {
  const { jobs, verify } = fixture();
  assert.deepEqual(verify(), evidence);
  jobs.push({ ...jobs[0], name: "Kubernetes E2E (sandbox)" });
  assert.throws(() => verify({ mode: "sandbox" }));
  assert.deepEqual(verify(), evidence);
  assert.throws(() => verify({ testedTree: headSha }));
  assert.throws(() => verify({ runnerImage: "Linux-X64-ubuntu24-20261213.1.0" }));
  assert.throws(() => verify({}, () => hash("new input")));
});

test("only push to main may query GitHub; provider errors are misses", () => {
  let calls = 0;
  const api = () => {
    calls++;
    throw Error("timeout");
  };
  for (const changes of [
    { event: "pull_request" },
    { event: "workflow_dispatch" },
    { ref: "refs/heads/feature" },
  ]) {
    assert.throws(() => verifyMerge({ ...context, ...changes }, api));
  }
  assert.equal(calls, 0);
  assert.throws(() => verifyMerge(context, api), /timeout/);
});

test("never guess from missing, duplicate or uncorrelated native records", () => {
  for (const key of ["pulls", "runs", "jobs", "artifacts"]) {
    const f = fixture();
    f[key].push(f[key][0]);
    assert.throws(() => f.verify(), `duplicate ${key}`);
    f[key].length = 0;
    assert.throws(() => f.verify(), `missing ${key}`);
  }
  for (const [key, changes] of Object.entries({
    pulls: [
      { head: { sha: headSha, repo: { full_name: "fork/repo" } } },
      { base: { repo, ref: "integration/x", sha: baseSha } },
      { merge_commit_sha: headSha },
      { merged_at: null },
    ],
    runs: [
      { event: "workflow_dispatch" },
      { path: "another.yml" },
      { head_sha: sha },
      { repository: null },
      { head_repository: null },
      { run_attempt: 3 },
      { conclusion: "cancelled" },
      { status: "in_progress" },
      { pull_requests: [] },
    ],
    jobs: [
      { run_attempt: 1 },
      { run_id: 80 },
      { head_sha: sha },
      { name: "Kubernetes E2E (sandbox)" },
      { conclusion: "failure" },
    ],
    artifacts: [
      { expired: true },
      { expires_at: at(-1) },
      { created_at: at(-190) },
      { created_at: at(-5) },
      { workflow_run: { id: 82, head_sha: headSha } },
      { size_in_bytes: 50000 },
      { name: `verification-kind-pr-37-${testedTree}-full-a1` },
    ],
  })) {
    for (const change of changes) {
      const f = fixture();
      Object.assign(f[key][0], change);
      assert.throws(() => f.verify(), `${key}: ${JSON.stringify(change)}`);
    }
  }
});

test("the exact execution, merge ref, Git parents and upload must all be proven", () => {
  for (const conclusion of ["failure", "cancelled", "skipped", null]) {
    for (const index of [0, 1, 2]) {
      const f = fixture();
      f.steps[index].conclusion = conclusion;
      assert.throws(() => f.verify());
    }
  }
  for (const change of [
    { tree: { sha } },
    { parents: [{ sha: headSha }] },
    { parents: [{ sha: headSha }, { sha: baseSha }] },
    { sha: headSha },
  ]) {
    const f = fixture();
    Object.assign(f.commit, change);
    assert.throws(() => f.verify());
  }
  const f = fixture();
  f.steps[1].name = `Record KIND evidence for refs/pull/38/merge at ${testedSha}`;
  assert.throws(() => f.verify());
});

test("wrong schema, types, unknown fields and mismatched receipt data are misses even with a matching file checksum", () => {
  for (const change of [
    { schema: "1" },
    { workflow: "ci.yml" },
    { repository: "fork/repo" },
    { pullRequest: "37" },
    { testedSha: headSha },
    { headSha: sha },
    { baseSha: sha },
    { testedTree: sha },
    { mode: "sandbox" },
    { runId: 82 },
    { runAttempt: 1 },
    { inputsSha256: undefined },
    { executed: false },
    { extra: 1 },
  ]) {
    assert.throws(() => fixture(JSON.stringify({ ...evidence, ...change })).verify());
  }
  for (const data of [
    "",
    "{",
    "{}",
    "x".repeat(4097),
    JSON.stringify(evidence).replace("{", '{"schema":1,'),
  ]) {
    assert.throws(() => fixture(data).verify());
  }
});

test("receipt download accepts only one bounded regular file with the provider digest", () => {
  for (const type of ["valid", "extra", "symlink", "oversized", "traversal"]) {
    const archive = execFileSync(process.platform === "win32" ? "python" : "python3", [
      "-I",
      "-c",
      `
import io, sys, zipfile
kind = sys.argv[1]
buf = io.BytesIO()
with zipfile.ZipFile(buf, 'w') as z:
    info = zipfile.ZipInfo(('../' if kind == 'traversal' else '') + 'kind-evidence.json')
    if kind == 'symlink': info.external_attr = 0o120777 << 16
    z.writestr(info, 'x' * 4097 if kind == 'oversized' else '{}')
    if kind == 'extra': z.writestr('other', 'x')
sys.stdout.buffer.write(buf.getvalue())`,
      type,
    ]);
    const read = () => readArchive(archive, `sha256:${hash(archive)}`);
    if (type === "valid") {
      assert.equal(read().toString(), "{}");
      assert.throws(() => readArchive(archive, "sha256:incorrect"));
    } else assert.throws(read);
  }
});

test("require actual passing cluster execution, never a successful empty or skipped suite", () => {
  const item = {
    name: "Kind.E2ETests.ClusterTests.ClusterRunsManifestAndCleansUp",
    status: "passed",
  };
  const check = (tests) =>
    verifyKindResult({
      results: {
        summary: { tests: tests.length, passed: tests.length, failed: 0, skipped: 0 },
        tests,
      },
    });
  check([item]);
  for (const tests of [
    [],
    [{ ...item, name: "Other" }],
    [{ ...item, status: "skipped" }],
    [{ ...item, status: "failed" }],
  ])
    assert.throws(() => check(tests));
});

test("canonical inputs include mode-specific charts, mutable image digests, node, tools and Keycloak source", () => {
  const inputs = {
    mode: "full",
    testedTree,
    imageId: `sha256:${hash("image")}`,
    source: hash("source"),
  };
  const { node, oci, urls } = materialReferences("full");
  assert.match(node, /@sha256:[a-f0-9]{64}$/);
  assert(
    oci.some((ref) => ref.includes("cilium")) && oci.some((ref) => ref.includes("redis-sentinel")),
  );
  assert(!materialReferences("sandbox").oci.some((ref) => ref.includes("cilium")));
  assert(urls.some((url) => url.includes("kind-linux-amd64.sha256sum")));
  const id = inputsFingerprint(inputs, hash);
  for (const change of [
    { mode: "sandbox" },
    { testedTree: sha },
    { source: hash("new source") },
    { imageId: `sha256:${hash("other")}` },
  ]) {
    assert.notEqual(inputsFingerprint({ ...inputs, ...change }, hash), id);
  }
  assert.notEqual(
    inputsFingerprint(inputs, (ref) => hash(ref.includes("redis-sentinel") ? "moved" : ref)),
    id,
  );
  assert.throws(() => inputsFingerprint(inputs, () => "unresolved"));
});
