import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { imageSourceFingerprint } from "../src/apps/keycloak-theme/image/build.mjs";

const workflow = ".github/workflows/ci.yml";
const appHost = "src/aspire/Teck.Cloud.AppHost";
const suite = "tests/e2e/kubernetes/Kind.E2ETests";
const filename = "kind-evidence.json";
const sha256 = (data) => createHash("sha256").update(data).digest("hex");
const gitId = (value) => typeof value === "string" && /^[a-f0-9]{40}$/.test(value);
const digest = (value) => typeof value === "string" && /^[a-f0-9]{64}$/.test(value);
const positive = (value) => Number.isSafeInteger(value) && value > 0;
const read = (file) => fs.readFileSync(file, "utf8");
const output = (name, value) => fs.appendFileSync(process.env.GITHUB_OUTPUT, `${name}=${value}\n`);
const command = (program, args, options) =>
  execFileSync(program, args, {
    timeout: 10000,
    maxBuffer: 2 * 1024 * 1024,
    stdio: ["pipe", "pipe", "pipe"],
    ...options,
  });
const git = (...args) => command("git", args).toString().trim();

export function verifyKindResult({ results }) {
  const { tests, summary } = results;
  assert(
    Array.isArray(tests) &&
      tests.length > 0 &&
      summary.tests === tests.length &&
      summary.passed === tests.length &&
      summary.failed === 0 &&
      summary.skipped === 0 &&
      tests.every((item) => item.status === "passed") &&
      tests.some(
        (item) => item.name === "Kind.E2ETests.ClusterTests.ClusterRunsManifestAndCleansUp",
      ),
    "Missing successful Kind.E2ETests cluster result",
  );
}

// The tree binds local sources, manifests, build contexts and lockfiles. Resolve the
// external references that can move independently of it, without pulling candidate images.
export function materialReferences(mode) {
  const hosting = read(`${appHost}/KindHostingExtensions.cs`);
  const node = hosting.match(
    /\.WithNodeImage\("(kindest\/node:[^"@]+@sha256:[a-f0-9]{64})"\)/,
  )?.[1];
  assert(node);
  const common = read(`${appHost}/KindCommonPlatform.cs`);
  const charts = Array.from(
    common.matchAll(/Chart\("[^"]+", "oci:\/\/([^"]+)", "([^"]+)"/g),
    ([, name, version]) => `${name}:${version}`,
  );
  assert.equal(charts.length, 8);
  if (mode === "full") {
    const [, cilium, version] = hosting.match(
      /AddHelmChart\("cilium", "oci:\/\/([^"]+)"\)\s*\.WithChartVersion\("([^"]+)"\)/,
    );
    charts.push(`${cilium}:${version}`);
    const [, istio, prefix] = hosting.match(
      /const string version = "([^"]+)";\s*return cluster.AddHelmChart\(name, \$"oci:\/\/([^"]+)\{chart\}"/,
    );
    for (const [, chart] of hosting.matchAll(/AddIstioChart\(cluster, "[^"]+", "([^"]+)"/g))
      charts.push(`${prefix}${chart}:${istio}`);
    assert.equal(charts.length, 13);
  }
  const images = new Set(["docker/dockerfile:1"]);
  for (const root of [suite, "deployment/base/identity", "deployment/local/identity"]) {
    for (const file of fs
      .readdirSync(root, { recursive: true })
      .filter((name) => !/^(?:bin|obj)[\\/]/.test(name) && /\.ya?ml$/.test(name))) {
      for (const [, image] of read(path.join(root, file)).matchAll(/^\s*image:\s*(\S+)/gm)) {
        if (!image.startsWith("localhost/teck/")) images.add(image);
      }
    }
  }
  const checksums = read(workflow).match(/https:\/\/\S+\.sha256(?:sum)?(?= )/g);
  const [gateway] = read(`${appHost}/Kubernetes/gateway-api/kustomization.yaml`).match(
    /https:\/\/\S+/g,
  );
  assert.equal(checksums.length, 3);
  return { node, oci: [...charts, ...images].sort(), urls: [...checksums, gateway].sort() };
}

function resolveMaterial(ref) {
  if (ref.startsWith("https://")) {
    const data = command("curl", ["-fsSL", "--proto", "=https", "--max-time", "9", ref], {
      maxBuffer: 8 * 1024 * 1024,
    });
    assert(data.length);
    if (ref.endsWith(".yaml")) return sha256(data);
    return data.toString().trim().split(/\s/)[0];
  }
  assert(/^[a-z0-9][a-z0-9./_-]*:[a-zA-Z0-9._-]+$/.test(ref));
  const manifest = command("docker", ["buildx", "imagetools", "inspect", "--raw", ref]);
  assert.equal(JSON.parse(manifest).schemaVersion, 2);
  return sha256(manifest);
}

export function inputsFingerprint(
  { mode, testedTree, imageId, source },
  resolve = resolveMaterial,
) {
  assert(gitId(testedTree) && digest(source) && /^sha256:[a-f0-9]{64}$/.test(imageId));
  const { node, oci, urls } = materialReferences(mode);
  const deadline = Date.now() + 60000;
  const resolved = [...oci, ...urls].map((ref) => {
    assert(Date.now() < deadline);
    const id = resolve(ref);
    assert(digest(id));
    return [ref, id];
  });
  const pins = git(
    "ls-tree",
    "-r",
    "HEAD",
    "--",
    workflow,
    ".node-version",
    "global.json",
    "bun.lock",
    "nx.json",
    "package.json",
    "Directory.Packages.props",
    `${suite}/packages.lock.json`,
    `${appHost}/packages.lock.json`,
  );
  assert(pins);
  return sha256(JSON.stringify({ mode, testedTree, pins, node, source, imageId, resolved }));
}

function receipt({
  repository,
  pullRequest,
  headSha,
  baseSha,
  testedSha,
  testedTree,
  mode,
  runId,
  runAttempt,
  runnerImage,
  inputsSha256,
}) {
  assert([pullRequest, runId, runAttempt].every(positive));
  assert([headSha, baseSha, testedSha, testedTree].every(gitId));
  assert(["full", "sandbox"].includes(mode) && digest(inputsSha256));
  assert(
    typeof runnerImage === "string" && /^Linux-X64-ubuntu\d+-\d+(?:\.\d+)+$/.test(runnerImage),
  );
  return {
    schema: 1,
    repository,
    workflow,
    pullRequest,
    headSha,
    baseSha,
    testedSha,
    testedTree,
    mode,
    runId,
    runAttempt,
    runnerImage,
    inputsSha256,
    executed: true,
  };
}

const artifactName = ({ pullRequest, testedTree, mode, runAttempt }) =>
  `verification-kind-pr-${pullRequest}-${testedTree}-${mode}-a${runAttempt}`;

function only(items) {
  assert(Array.isArray(items) && items.length === 1);
  return items[0];
}

// Never select from a partial page or infer the executed attempt from a run's conclusion.
function page(response, key) {
  const items = response[key];
  assert(Array.isArray(items) && items.length === response.total_count);
  return items;
}
const succeeded = (item) => item.status === "completed" && item.conclusion === "success";

export function verifyMerge(context, api, download, fingerprint, now = Date.now()) {
  const { repository, sha, testedTree, mode, runnerImage } = context;
  assert(context.event === "push" && context.ref === "refs/heads/main" && gitId(sha));
  const pulls = api(`commits/${sha}/pulls?per_page=100`);
  assert(Array.isArray(pulls) && pulls.length < 100);
  const pr = only(
    pulls.filter(
      (item) => item.merge_commit_sha === sha && item.merged_at && item.base.ref === "main",
    ),
  );
  const { number: pullRequest } = pr;
  const headSha = pr.head.sha;
  assert(
    positive(pullRequest) &&
      gitId(headSha) &&
      pr.head.repo?.full_name === repository &&
      pr.base.repo?.full_name === repository,
  );
  const runs = page(
    api(`actions/workflows/ci.yml/runs?event=pull_request&head_sha=${headSha}&per_page=100`),
    "workflow_runs",
  );
  const run = only(
    runs.filter(
      (item) =>
        item.event === "pull_request" &&
        item.head_sha === headSha &&
        item.path === workflow &&
        succeeded(item),
    ),
  );
  const { id: runId, run_attempt: runAttempt } = run;
  assert(
    positive(runId) &&
      positive(runAttempt) &&
      run.repository?.full_name === repository &&
      run.head_repository?.full_name === repository,
  );
  const link = only(run.pull_requests);
  const baseSha = link.base.sha;
  assert(
    link.number === pullRequest &&
      link.head.sha === headSha &&
      link.base.ref === "main" &&
      gitId(baseSha) &&
      baseSha === pr.base.sha,
  );
  const jobs = page(api(`actions/runs/${runId}/attempts/${runAttempt}/jobs?per_page=100`), "jobs");
  const job = only(jobs.filter((item) => item.name === `Kubernetes E2E (${mode})`));
  assert(
    job.run_id === runId &&
      job.run_attempt === runAttempt &&
      job.head_sha === headSha &&
      succeeded(job),
  );
  const execution = only(job.steps.filter((step) => step.name === "Selected Kubernetes E2E"));
  assert(succeeded(execution));
  // Actions captures github.ref and github.sha in this exact attempt's step name.
  // The PR head alone is NOT the synthetic merge commit checked out for testing.
  const prefix = `Record KIND evidence for refs/pull/${pullRequest}/merge at `;
  const record = only(job.steps.filter((step) => step.name.startsWith(prefix)));
  const testedSha = record.name.slice(prefix.length);
  assert(succeeded(record) && record.number > execution.number && gitId(testedSha));
  const commit = api(`git/commits/${testedSha}`);
  assert(commit.sha === testedSha && commit.tree.sha === testedTree);
  assert.deepEqual(
    commit.parents.map((parent) => parent.sha),
    [baseSha, headSha],
  );
  const name = artifactName({ pullRequest, testedTree, mode, runAttempt });
  const artifacts = page(api(`actions/runs/${runId}/artifacts?per_page=100`), "artifacts");
  const artifact = only(artifacts.filter((item) => item.name === name));
  assert(
    positive(artifact.id) &&
      artifact.workflow_run?.id === runId &&
      artifact.workflow_run.head_sha === headSha,
  );
  const created = Date.parse(artifact.created_at);
  assert(
    artifact.expired === false &&
      Date.parse(artifact.expires_at) > now &&
      created <= now &&
      now - created < 7 * 86400000,
  );
  assert(
    created >= Date.parse(job.started_at) &&
      created <= Date.parse(job.completed_at) &&
      Date.parse(job.completed_at) <= Date.parse(pr.merged_at),
  );
  assert(positive(artifact.size_in_bytes) && artifact.size_in_bytes <= 16384);
  const data = download(artifact);
  assert(data.length > 0 && data.length <= 4096);
  const upload = only(
    job.steps.filter((step) => step.name === `Upload KIND evidence ${sha256(data)}`),
  );
  assert(succeeded(upload) && upload.number > record.number);
  const expected = receipt({
    repository,
    pullRequest,
    headSha,
    baseSha,
    testedSha,
    testedTree,
    mode,
    runId,
    runAttempt,
    runnerImage,
    inputsSha256: fingerprint(),
  });
  // Canonical bytes also reject duplicate keys and unexpected fields/types.
  assert.equal(data.toString(), JSON.stringify(expected));
  return expected;
}

// Do not extract an untrusted archive. Inspect the sole entry, bound decompression,
// and write only the JSON bytes to a fixed name in our own private directory.
export function readArchive(archive, expectedDigest) {
  assert(archive.length <= 16384 && `sha256:${sha256(archive)}` === expectedDigest);
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "teck."));
  try {
    command(
      process.platform === "win32" ? "python" : "python3",
      [
        "-I",
        "-c",
        `
import io, stat, sys, zipfile
with zipfile.ZipFile(io.BytesIO(sys.stdin.buffer.read())) as z:
    entry, = z.infolist()
    if entry.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED):
        raise ValueError()
    if entry.orig_filename != 'kind-evidence.json' or stat.S_IFMT(entry.external_attr >> 16) not in (0, stat.S_IFREG) or not 0 < entry.file_size <= 4096:
        raise ValueError()
    with open('kind-evidence.json', 'xb') as f:
        f.write(z.read(entry))
`,
      ],
      { cwd: dir, input: archive },
    );
    return fs.readFileSync(path.join(dir, filename));
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

function main(action, env) {
  const result = () =>
    verifyKindResult(JSON.parse(read(path.join(env.RUNNER_TEMP, "kind-results/tests.json"))));
  if (action === "result") return result();
  const {
    GITHUB_EVENT_NAME: event,
    GITHUB_REF: ref,
    GITHUB_REPOSITORY: repository,
    GITHUB_SHA: sha,
    TECK_KIND_MODE: mode,
    KEYCLOAK_IMAGE_ID: imageId,
  } = env;
  const testedSha = git("rev-parse", "HEAD");
  const testedTree = git("rev-parse", "HEAD^{tree}");
  assert(sha === testedSha && /^[\w.-]+\/[\w.-]+$/.test(repository));
  const runnerImage = [env.RUNNER_OS, env.RUNNER_ARCH, env.ImageOS, env.ImageVersion].join("-");
  const fingerprint = (source = imageSourceFingerprint()) =>
    inputsFingerprint({ mode, testedTree, imageId, source });
  if (action === "reuse") {
    const gh = (resource, options) =>
      command("gh", ["api", `repos/${repository}/${resource}`], options);
    const evidence = verifyMerge(
      { event, ref, repository, sha, mode, testedTree, runnerImage },
      (resource) => JSON.parse(gh(resource)),
      (artifact) =>
        readArchive(
          gh(`actions/artifacts/${artifact.id}/zip`, { maxBuffer: 16384 }),
          artifact.digest,
        ),
      fingerprint,
    );
    fs.appendFileSync(
      env.GITHUB_STEP_SUMMARY,
      `Reused KIND ${mode}: PR #${evidence.pullRequest}, run ${evidence.runId} attempt ${evidence.runAttempt}, tested tree ${testedTree}, inputs ${evidence.inputsSha256}.\n`,
    );
    output("reused", "true");
    return;
  }
  assert(event === "pull_request" && env.GITHUB_BASE_REF === "main");
  const { number: pullRequest, pull_request: pr } = JSON.parse(read(env.GITHUB_EVENT_PATH));
  assert(
    ref === `refs/pull/${pullRequest}/merge` &&
      pr.head.repo.full_name === repository &&
      pr.base.repo.full_name === repository &&
      pr.base.ref === "main",
  );
  const headSha = pr.head.sha;
  const baseSha = pr.base.sha;
  assert.equal(git("show", "-s", "--format=%P", "HEAD"), `${baseSha} ${headSha}`);
  if (action === "inputs") {
    try {
      output("fingerprint", fingerprint());
    } catch {
      console.warn("KIND material identifiers unavailable; execution will not be reusable.");
    }
    return;
  }
  assert.equal(action, "record");
  result();
  const runId = Number(env.GITHUB_RUN_ID);
  const runAttempt = Number(env.GITHUB_RUN_ATTEMPT);
  let inputsSha256 = env.KIND_INPUTS;
  try {
    assert(digest(inputsSha256));
    const image = JSON.parse(read(`${appHost}/Identity/runtime.json`)).image;
    const [loaded] = JSON.parse(command("docker", ["image", "inspect", image]));
    assert.equal(loaded.Id, imageId);
    // Theme compilation can add generated files. Compare the loaded image's source
    // label to the pre-build checkout instead of fingerprinting generated resources.
    const source = loaded.Config.Labels["org.teck.cloud.source-sha256"];
    assert(digest(source));
    assert.equal(fingerprint(source), inputsSha256);
  } catch {
    // Still record the successful execution, but never let unresolved or moving
    // inputs produce a fingerprint in the verified, reusable domain.
    inputsSha256 = sha256(
      JSON.stringify({ unverified: true, mode, testedTree, runId, runAttempt, inputsSha256 }),
    );
    console.warn("KIND inputs not verified; main must execute this mode.");
  }
  const evidence = receipt({
    repository,
    pullRequest,
    headSha,
    baseSha,
    testedSha,
    testedTree,
    mode,
    runId,
    runAttempt,
    runnerImage,
    inputsSha256,
  });
  const data = JSON.stringify(evidence);
  fs.writeFileSync(path.join(env.RUNNER_TEMP, filename), data, { flag: "wx" });
  output("name", artifactName(evidence));
  output("sha256", sha256(data));
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const action = process.argv[2];
  try {
    main(action, process.env);
  } catch (error) {
    if (action !== "reuse") throw error;
    console.log("No unique verified KIND execution with matching inputs; running fresh.");
  }
}
