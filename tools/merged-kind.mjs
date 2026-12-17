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
const openbaoManifest = `${suite}/PlatformManifests/openbao.yaml`;
const probeImage = "localhost/teck/identity-cluster-probe:local";
const probeDockerfile = "tests/fixtures/Identity.ClusterProbe/Dockerfile";
const defaultRuntime = () => process.env.ASPIRE_CONTAINER_RUNTIME ?? "docker";
const filename = "kind-evidence.json";
const sha256 = (data) => createHash("sha256").update(data).digest("hex");
const gitId = (value) => typeof value === "string" && /^[a-f0-9]{40}$/.test(value);
const digest = (value) => typeof value === "string" && /^[a-f0-9]{64}$/.test(value);
const imageDigest = (value) => typeof value === "string" && /^sha256:[a-f0-9]{64}$/.test(value);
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

const helmValues = (source) =>
  Array.from(
    source.matchAll(/\.WithHelmValue\("([^"]+)", "([^"]+)"\)/g),
    ([, key, value]) => `${key}=${value}`,
  );
const chartSpec = (name, chart, version, namespace, source) => ({
  name,
  chart,
  version,
  namespace,
  values: helmValues(source),
});

function chartSpecs(mode, hosting = read(`${appHost}/KindHostingExtensions.cs`)) {
  assert(["full", "sandbox"].includes(mode));
  const common = read(`${appHost}/KindCommonPlatform.cs`);
  const charts = Array.from(
    common.matchAll(
      /Chart\("([^"]+)", "oci:\/\/([^"]+)", "([^"]+)", "([^"]+)"\)((?:\s*\.WithHelmValue\("[^"]+", "[^"]+"\))*)/g,
    ),
    ([, ...spec]) => chartSpec(...spec),
  );
  assert.equal(charts.length, 8);
  if (mode === "full") {
    const [, ...cilium] = hosting.match(
      /AddHelmChart\("(cilium)", "oci:\/\/([^"]+)"\)\s*\.WithChartVersion\("([^"]+)"\)\s*\.WithNamespace\("([^"]+)"\)((?:\s*\.WithHelmValue\("[^"]+", "[^"]+"\))*)/,
    );
    charts.push(chartSpec(...cilium));
    const [, version, prefix, namespace] = hosting.match(
      /const string version = "([^"]+)";\s*return cluster.AddHelmChart\(name, \$"oci:\/\/([^"]+)\{chart\}"\)\s*\.WithChartVersion\(version\)\s*\.WithNamespace\("([^"]+)"\)/,
    );
    for (const [, name, chart, source] of hosting.matchAll(
      /AddIstioChart\(cluster, "([^"]+)", "([^"]+)"\)((?:\s*\.WithHelmValue\("[^"]+", "[^"]+"\))*)/g,
    )) {
      charts.push(chartSpec(name, `${prefix}${chart}`, version, namespace, source));
    }
    assert.equal(charts.length, 13);
  }
  return charts;
}

const workloadKinds = new Set([
  "Deployment",
  "StatefulSet",
  "DaemonSet",
  "Job",
  "CronJob",
  "Pod",
  "ReplicaSet",
  "ReplicationController",
]);
const imageFields = /^[ \t]*(?:-[ \t]+)?image:[ \t]*([^\r\n]*)$/gm;
const manifestImageFields = /^[ \t]*(?:-[ \t]+)?image(?:Name)?:[ \t]*([^\r\n]*)$/gm;
const imageReference =
  /^(?:[a-z0-9][a-z0-9.-]*(?::[0-9]+)?\/)?[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:\/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*(?::[\w][\w.-]{0,127})?(?:@sha256:([a-f0-9]{64}))?$/;

// Reuse runs before workspace dependencies are installed. Read the block YAML
// fields emitted by Helm and used by the checked-in KIND manifests.
function yamlScalar(raw) {
  const value = raw.trim();
  if (value.startsWith('"') || value.startsWith("'")) {
    const quoted = value.match(/^(['"])(.*?)\1(?:[ \t]+#.*)?$/);
    assert(quoted, "Invalid quoted YAML value");
    return quoted[2];
  }
  return value.replace(/(?:^|[ \t]+)#.*$/, "").trimEnd();
}

function field(lines, key) {
  if (!lines?.length) return;
  const indent = lines[0].match(/^ */)[0];
  const prefix = `${indent}${key}:`;
  let found;
  for (let i = 0; i < lines.length; i++) {
    if (!lines[i].startsWith(prefix)) continue;
    assert(!found, `Duplicate YAML field: ${key}`);
    let end = i + 1;
    while (lines[end]?.startsWith(`${indent} `)) end++;
    found = { value: yamlScalar(lines[i].slice(prefix.length)), lines: lines.slice(i + 1, end) };
    i = end - 1;
  }
  return found;
}

function manifestDocuments(manifests) {
  assert(typeof manifests === "string", "Missing YAML manifests");
  return manifests.split(/^---[ \t]*(?:#.*)?\r?$/m).flatMap((doc) => {
    const lines = doc.split(/\r?\n/).filter((line) => !/^[ \t]*(?:#.*)?$/.test(line));
    if (!lines.length) return [];
    const kind = field(lines, "kind")?.value;
    assert(kind && /^[A-Za-z][A-Za-z0-9]*$/.test(kind), "Missing or invalid Kubernetes kind");
    return [{ doc, lines, kind }];
  });
}

function imageParts(ref) {
  const parts = imageReference.exec(ref);
  assert(parts, `Invalid OCI image reference: ${ref}`);
  return parts;
}

function addExternalImage(images, ref) {
  imageParts(ref);
  if (!ref.startsWith("localhost/teck/")) images.add(ref);
}

export function manifestImageReferences(manifests) {
  const images = new Set();
  for (const { doc, lines, kind } of manifestDocuments(manifests)) {
    if (kind === "Cluster" && field(lines, "apiVersion")?.value === "postgresql.cnpg.io/v1") {
      const spec = field(lines, "spec");
      assert(field(spec?.lines, "imageName")?.value, "CNPG Cluster requires spec.imageName");
    }
    for (const [, value] of doc.matchAll(manifestImageFields)) {
      addExternalImage(images, yamlScalar(value));
    }
  }
  return [...images].sort();
}

export function extractWorkloadImages(manifests) {
  return workloadImages(manifestDocuments(manifests));
}

function workloadImages(documents) {
  const images = new Set();
  for (const { doc, kind } of documents) {
    if (!workloadKinds.has(kind)) continue;
    for (const [, value] of doc.matchAll(imageFields)) {
      const ref = yamlScalar(value);
      if (/\{\{|\}\}|\s/.test(ref)) continue;
      addExternalImage(images, ref);
    }
  }
  return [...images].sort();
}

function operatorEnv(documents, name) {
  const { lines } = only(
    documents.filter(
      ({ kind, lines }) =>
        kind === "Deployment" && field(field(lines, "metadata")?.lines, "name")?.value === name,
    ),
  );
  const env = new Map();
  // Match block env entries (including Helm's indentless sequence form).
  for (let i = 0; i < lines.length; i++) {
    const entry = lines[i].match(/^( *)env:[ \t]*$/);
    if (!entry) continue;
    const indent = entry[1].length;
    while (lines[i + 1]) {
      const item = lines[i + 1].match(/^( *)-[ \t]+name:[ \t]*(.*)$/);
      if (!item || item[1].length < indent) break;
      i++;
      const key = yamlScalar(item[2]);
      const start = i + 1;
      while (lines[i + 1]?.startsWith(`${item[1]}  `)) i++;
      assert(!env.has(key), `Duplicate environment variable in ${name}: ${key}`);
      env.set(key, field(lines.slice(start, i + 1), "value")?.value);
    }
  }
  return env;
}

function defaultRender({ name, chart, version, namespace, values }, timeout) {
  return command(
    "helm",
    [
      "template",
      name,
      `oci://${chart}`,
      "--version",
      version,
      "--namespace",
      namespace,
      ...values.flatMap((value) => ["--set", value]),
    ],
    { encoding: "utf8", timeout, maxBuffer: 16 * 1024 * 1024 },
  );
}

export function workloadReferences(mode, render, openbao = read(openbaoManifest)) {
  const images = new Set();
  for (const spec of chartSpecs(mode)) {
    const documents = manifestDocuments(render(spec));
    const rendered = workloadImages(documents);
    assert(
      rendered.length || ["kgateway-crds", "istio-base"].includes(spec.name),
      `No workload images rendered for ${spec.name}`,
    );
    for (const ref of rendered) images.add(ref);
    if (spec.name === "kgateway") {
      const env = operatorEnv(documents, "kgateway");
      const registry = env.get("KGW_DEFAULT_IMAGE_REGISTRY");
      const tag = env.get("KGW_DEFAULT_IMAGE_TAG");
      assert(registry && tag, "Missing kgateway proxy image registry or tag");
      for (const name of ["envoy-wrapper", "sds"])
        addExternalImage(images, `${registry}/${name}:${tag}`);
    }
    if (spec.name === "openbao-operator") {
      const cluster = only(
        manifestDocuments(openbao).filter(
          ({ kind, lines }) =>
            kind === "OpenBaoCluster" &&
            field(lines, "apiVersion")?.value === "openbao.org/v1alpha1",
        ),
      );
      const baoSpec = field(cluster.lines, "spec")?.lines;
      const image = field(baoSpec, "image");
      const version = field(baoSpec, "version")?.value;
      assert(
        image?.value || (!image && version),
        "OpenBaoCluster requires spec.image or spec.version",
      );
      addExternalImage(images, image?.value ?? `openbao/openbao:${version}`);
      const selfInit = field(baoSpec, "selfInit");
      const enabled = field(selfInit?.lines, "enabled");
      assert(
        !selfInit?.value && (!enabled || ["true", "false"].includes(enabled.value)),
        "Invalid OpenBaoCluster selfInit configuration",
      );
      if (enabled?.value === "true") {
        const env = operatorEnv(documents, "openbao-operator-controller");
        let initImage = env.get("OPERATOR_INIT_IMAGE");
        if (!initImage) {
          const repo = env.get("OPERATOR_INIT_IMAGE_REPOSITORY") || "ghcr.io/kubebao/openbao-init";
          const operatorVersion = env.get("OPERATOR_VERSION");
          assert(operatorVersion, "Missing OpenBao OPERATOR_VERSION for the self-init image");
          initImage = `${repo}:${operatorVersion}`;
        }
        addExternalImage(images, initImage);
      }
    }
  }
  return [...images].sort();
}

// The tree binds local sources, manifests, build contexts and lockfiles. Resolve the
// external references that can move independently of it, without pulling candidate images.
export function materialReferences(mode) {
  const hosting = read(`${appHost}/KindHostingExtensions.cs`);
  const node = hosting.match(
    /\.WithNodeImage\("(kindest\/node:[^"@]+@sha256:[a-f0-9]{64})"\)/,
  )?.[1];
  assert(node);
  const charts = chartSpecs(mode, hosting).map(({ chart, version }) => `${chart}:${version}`);
  const images = new Set(["docker/dockerfile:1", ...charts]);
  for (const root of [suite, "deployment/base/identity", "deployment/local/identity"]) {
    for (const file of fs
      .readdirSync(root, { recursive: true })
      .filter((name) => !/^(?:bin|obj)[\\/]/.test(name) && /\.ya?ml$/.test(name))) {
      for (const image of manifestImageReferences(read(path.join(root, file)))) images.add(image);
    }
  }
  const checksums = read(workflow).match(/https:\/\/\S+\.sha256(?:sum)?(?= )/g);
  const [gateway] = read(`${appHost}/Kubernetes/gateway-api/kustomization.yaml`).match(
    /https:\/\/\S+/g,
  );
  assert.equal(checksums.length, 3);
  return { node, oci: [...images].sort(), urls: [...checksums, gateway].sort() };
}

export function resolveMaterial(ref, timeout = 10000) {
  if (ref.startsWith("https://")) {
    const data = command("curl", ["-fsSL", "--proto", "=https", "--max-time", "9", ref], {
      timeout,
      maxBuffer: 8 * 1024 * 1024,
    });
    assert(data.length);
    if (ref.endsWith(".yaml")) return sha256(data);
    return data.toString().trim().split(/\s/)[0];
  }
  const [, pinned] = imageParts(ref);
  if (pinned) return pinned;
  const manifest = command("docker", ["buildx", "imagetools", "inspect", "--raw", ref], {
    timeout,
  });
  assert.equal(JSON.parse(manifest).schemaVersion, 2);
  return sha256(manifest);
}

function canonicalJson(value) {
  if (value === null || typeof value !== "object") return JSON.stringify(value);
  if (Array.isArray(value)) return `[${value.map(canonicalJson).join(",")}]`;
  const fields = Object.keys(value)
    .sort()
    .map((key) => `${JSON.stringify(key)}:${canonicalJson(value[key])}`);
  return `{${fields.join(",")}}`;
}

// Image IDs include build timestamps. Bind the ordered filesystem layers and
// runtime configuration instead, including the browser and its OS dependencies.
export function imageContentIdentity({
  Os: os,
  Architecture: architecture,
  RootFS,
  Config: config,
}) {
  for (const field of [os, architecture]) {
    assert(typeof field === "string" && /^[a-z0-9][a-z0-9_-]*$/.test(field));
  }
  assert.equal(RootFS?.Type, "layers");
  const layers = RootFS.Layers;
  assert(Array.isArray(layers) && layers.length > 0 && layers.every(imageDigest));
  assert(config !== null && typeof config === "object" && !Array.isArray(config));
  return `sha256:${sha256(canonicalJson({ os, architecture, layers, config }))}`;
}

export function probeImageIdentity({
  build = false,
  run = command,
  runtime = defaultRuntime(),
} = {}) {
  assert(
    runtime === "docker" || runtime === "podman",
    "ASPIRE_CONTAINER_RUNTIME must be docker or podman.",
  );
  if (build) {
    run(runtime, ["build", "--no-cache", "-f", probeDockerfile, "-t", probeImage, "."], {
      timeout: 600000,
      maxBuffer: 16 * 1024 * 1024,
    });
  }
  return imageContentIdentity(only(JSON.parse(run(runtime, ["image", "inspect", probeImage]))));
}

function materialSnapshot(
  { mode, testedTree, imageId, source },
  resolve = resolveMaterial,
  render = defaultRender,
) {
  assert(gitId(testedTree) && digest(source) && imageDigest(imageId));
  const deadline = performance.now() + 240000;
  const remaining = (limit) => {
    const time = Math.floor(deadline - performance.now());
    assert(time > 0, "KIND material verification timed out");
    return Math.min(time, limit);
  };
  const { node, oci, urls } = materialReferences(mode);
  const workloads = workloadReferences(mode, (spec) => render(spec, remaining(60000)));
  const resolved = [...new Set([...oci, ...workloads, ...urls])].sort().map((ref) => {
    const id = resolve(ref, remaining(10000));
    assert(digest(id), `Missing immutable identifier for ${ref}`);
    return [ref, id];
  });
  const pins = command(
    "git",
    [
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
    ],
    { encoding: "utf8", timeout: remaining(10000) },
  ).trim();
  assert(pins);
  remaining(1);
  return { mode, testedTree, pins, node, source, imageId, resolved };
}

const materialFingerprint = (snapshot) => sha256(JSON.stringify(snapshot));
const fullFingerprint = (snapshot, probeImageId) =>
  sha256(JSON.stringify({ ...snapshot, probeImageId }));

export function inputsFingerprint(inputs, resolve, render) {
  const { probeImageId } = inputs;
  assert(imageDigest(probeImageId), "Missing or invalid probe image identity");
  return fullFingerprint(materialSnapshot(inputs, resolve, render), probeImageId);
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
  const json = data.toString();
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
    inputsSha256: JSON.parse(json).inputsSha256,
  });
  // Reject malformed or unrelated receipts before rebuilding the probe.
  assert.equal(json, JSON.stringify(expected));
  assert.equal(expected.inputsSha256, fingerprint());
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
  const materials = { mode, testedTree, imageId };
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
      () =>
        inputsFingerprint({
          ...materials,
          source: imageSourceFingerprint(),
          probeImageId: probeImageIdentity({ build: true }),
        }),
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
      const snapshot = materialSnapshot({ ...materials, source: imageSourceFingerprint() });
      output("fingerprint", materialFingerprint(snapshot));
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
    const snapshot = materialSnapshot({ ...materials, source });
    assert.equal(materialFingerprint(snapshot), inputsSha256);
    inputsSha256 = fullFingerprint(snapshot, probeImageIdentity({ build: false }));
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
