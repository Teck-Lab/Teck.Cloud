import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import test from "node:test";
import {
  extractWorkloadImages,
  imageContentIdentity,
  inputsFingerprint,
  manifestImageReferences,
  materialReferences,
  probeImageIdentity,
  readArchive,
  resolveMaterial,
  verifyKindResult,
  verifyMerge,
  workloadReferences,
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
    `{"schema":1,${JSON.stringify(evidence).slice(1)}`,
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

const probe = {
  Os: "linux",
  Architecture: "amd64",
  RootFS: { Type: "layers", Layers: [`sha256:${hash("base")}`, `sha256:${hash("browser")}`] },
  Config: { User: "app", Labels: { vendor: "teck", version: "1" }, Cmd: ["run", "--browser"] },
};
const inputs = {
  mode: "full",
  testedTree,
  imageId: `sha256:${hash("image")}`,
  source: hash("source"),
  probeImageId: imageContentIdentity(probe),
};
const proxyEnv = {
  KGW_DEFAULT_IMAGE_REGISTRY: "registry.example/kgateway",
  KGW_DEFAULT_IMAGE_TAG: "v2.5.2",
};
const baoEnv = { OPERATOR_VERSION: "0.6.1" };
const postgresImage = "ghcr.io/cloudnative-pg/postgresql:18.6-system-trixie";
const controllerImage = (name) => `registry.example/controllers/${name}:test`;

function renderDeployment(name, env = {}) {
  const entries = Object.entries(env)
    .map(([key, value]) => `        - name: ${key}\n          value: "${value}"\n`)
    .join("");
  return `
apiVersion: apps/v1
kind: Deployment
metadata:
  name: ${name}
spec:
  template:
    spec:
      containers:
      - image: ${controllerImage(name)}
        name: controller
${entries ? `        env:\n${entries}` : ""}`;
}

function fakeRender({ name }) {
  if (["kgateway-crds", "istio-base"].includes(name)) {
    return "apiVersion: apiextensions.k8s.io/v1\nkind: CustomResourceDefinition\n";
  }
  if (name === "kgateway") return renderDeployment(name, proxyEnv);
  if (name === "openbao-operator") return renderDeployment("openbao-operator-controller", baoEnv);
  return renderDeployment(name);
}

test("probe identity ignores rebuild metadata and key order, not layers, platform or runtime config", () => {
  const id = imageContentIdentity({ ...probe, Id: "first", Created: "yesterday" });
  assert.match(id, /^sha256:[a-f0-9]{64}$/);
  assert.equal(
    imageContentIdentity({
      ...probe,
      Id: "second",
      Created: "today",
      RepoTags: ["other:local"],
      Config: { Cmd: probe.Config.Cmd, Labels: { version: "1", vendor: "teck" }, User: "app" },
    }),
    id,
  );
  for (const change of [
    { Os: "windows" },
    { Architecture: "arm64" },
    { RootFS: { ...probe.RootFS, Layers: probe.RootFS.Layers.toReversed() } },
    { Config: { ...probe.Config, User: "root" } },
    { Config: { ...probe.Config, Cmd: probe.Config.Cmd.toReversed() } },
  ]) {
    assert.notEqual(imageContentIdentity({ ...probe, ...change }), id);
  }
});

test("unverified platform, filesystem or config cannot identify a probe", () => {
  for (const change of [
    { Os: "" },
    { Architecture: 64 },
    { RootFS: null },
    { RootFS: { ...probe.RootFS, Type: "unknown" } },
    { RootFS: { Type: "layers", Layers: [] } },
    { RootFS: { Type: "layers", Layers: [...probe.RootFS.Layers, "sha256:bad"] } },
    { Config: null },
    { Config: [] },
  ]) {
    assert.throws(() => imageContentIdentity({ ...probe, ...change }));
  }
});

test("record inspects the existing probe; reuse rebuilds without cache before inspection", () => {
  const tag = "localhost/teck/identity-cluster-probe:local";
  const dockerfile = "tests/fixtures/Identity.ClusterProbe/Dockerfile";
  const calls = [];
  const run = (...args) => {
    calls.push(args);
    if (args[1][0] === "image") return Buffer.from(JSON.stringify([probe]));
  };
  assert.equal(probeImageIdentity({ runtime: "docker", run }), inputs.probeImageId);
  assert.deepEqual(calls, [["docker", ["image", "inspect", tag]]]);
  calls.length = 0;
  assert.equal(probeImageIdentity({ runtime: "podman", build: true, run }), inputs.probeImageId);
  assert.deepEqual(calls, [
    [
      "podman",
      ["build", "--no-cache", "-f", dockerfile, "-t", tag, "."],
      { timeout: 600000, maxBuffer: 16 * 1024 * 1024 },
    ],
    ["podman", ["image", "inspect", tag]],
  ]);
});

test("probe inspection rejects ambiguous or missing images and never uses a stale build", () => {
  const runtime = "docker";
  for (const output of ["", "{", "[]", JSON.stringify(probe), JSON.stringify([probe, probe])]) {
    assert.throws(() => probeImageIdentity({ runtime, run: () => output }));
  }
  const run = (_, args) => {
    if (args[0] === "build") throw Error("build failed");
    return JSON.stringify([probe]);
  };
  assert.throws(() => probeImageIdentity({ runtime, build: true, run }), /build failed/);
  assert.throws(() => probeImageIdentity({ runtime: "other", run }), /docker or podman/);
});

test("a matching KIND receipt is reusable only with the same verified browser image", () => {
  const fingerprint = (probeImageId) =>
    inputsFingerprint({ ...inputs, probeImageId }, hash, fakeRender);
  const recorded = { ...evidence, inputsSha256: fingerprint(inputs.probeImageId) };
  const { verify } = fixture(JSON.stringify(recorded));
  assert.deepEqual(
    verify({}, () => fingerprint(inputs.probeImageId)),
    recorded,
  );
  const changed = imageContentIdentity({
    ...probe,
    RootFS: {
      Type: "layers",
      Layers: [probe.RootFS.Layers[0], `sha256:${hash("updated browser")}`],
    },
  });
  assert.notEqual(fingerprint(changed), recorded.inputsSha256);
  assert.throws(() => verify({}, () => fingerprint(changed)));
  assert.throws(() => verify({}, () => fingerprint(undefined)), /probe image identity/);
});

test("missing or malformed probe identity fails before resolving any external materials", () => {
  for (const probeImageId of [undefined, null, "sha256:abc", hash("tag"), [inputs.probeImageId]]) {
    assert.throws(
      () => inputsFingerprint({ ...inputs, probeImageId }, hash, () => assert.fail("rendered")),
      /probe image identity/,
    );
  }
});

test("a mismatched receipt is rejected before rebuilding the probe", () => {
  const { verify } = fixture(JSON.stringify({ ...evidence, runnerImage: "wrong" }));
  let built = false;
  assert.throws(() =>
    verify({}, () => {
      built = true;
      return inputsSha256;
    }),
  );
  assert.equal(built, false);
});

test("canonical inputs include mode-specific charts, mutable image digests, node, tools and Keycloak source", () => {
  const { node, oci, urls } = materialReferences("full");
  assert.match(node, /@sha256:[a-f0-9]{64}$/);
  assert(
    oci.some((ref) => ref.includes("cilium")) && oci.some((ref) => ref.includes("redis-sentinel")),
  );
  assert(!materialReferences("sandbox").oci.some((ref) => ref.includes("cilium")));
  assert(oci.includes(postgresImage));
  assert(urls.some((url) => url.includes("kind-linux-amd64.sha256sum")));
  const id = inputsFingerprint(inputs, hash, fakeRender);
  for (const change of [
    { mode: "sandbox" },
    { testedTree: sha },
    { source: hash("new source") },
    { imageId: `sha256:${hash("other")}` },
  ]) {
    assert.notEqual(inputsFingerprint({ ...inputs, ...change }, hash, fakeRender), id);
  }
  assert.notEqual(
    inputsFingerprint(
      inputs,
      (ref) => hash(ref.includes("redis-sentinel") ? "moved" : ref),
      fakeRender,
    ),
    id,
  );
});

test("a rendered image moving behind an unchanged set of chart digests invalidates reuse", () => {
  const id = inputsFingerprint(inputs, hash, fakeRender);
  assert.equal(inputsFingerprint(inputs, hash, fakeRender), id);
  assert.notEqual(
    inputsFingerprint(
      inputs,
      (ref) => hash(ref === controllerImage("cert-manager") ? "moved" : ref),
      fakeRender,
    ),
    id,
  );
});

test("render specs mirror AppHost values and both modes resolve controller-selected operands", () => {
  for (const mode of ["sandbox", "full"]) {
    const specs = new Map();
    const resolved = [];
    inputsFingerprint(
      { ...inputs, mode },
      (ref) => {
        resolved.push(ref);
        return hash(ref);
      },
      (spec) => {
        specs.set(spec.name, spec);
        return fakeRender(spec);
      },
    );
    assert.equal(specs.size, mode === "full" ? 13 : 8);
    assert.deepEqual(specs.get("cert-manager"), {
      name: "cert-manager",
      chart: "quay.io/jetstack/charts/cert-manager",
      version: "v1.21.3",
      namespace: "cert-manager",
      values: ["crds.enabled=true"],
    });
    assert.deepEqual(specs.get("cnpg").values, ["fullnameOverride=cnpg"]);
    if (mode === "full") {
      assert.deepEqual(specs.get("cilium").values, [
        "operator.replicas=1",
        "ipam.mode=kubernetes",
        "kubeProxyReplacement=false",
        "cni.exclusive=false",
        "bpf.masquerade=false",
      ]);
      assert.deepEqual(specs.get("istiod").values, ["profile=ambient"]);
      assert.deepEqual(specs.get("istio-cni").values, ["profile=ambient"]);
      assert.deepEqual(specs.get("ztunnel").values, []);
    }
    for (const ref of [
      "registry.example/kgateway/envoy-wrapper:v2.5.2",
      "registry.example/kgateway/sds:v2.5.2",
      "openbao/openbao:2.7.2",
      "ghcr.io/kubebao/openbao-init:0.6.1",
      postgresImage,
    ])
      assert(resolved.includes(ref), `${mode} did not resolve ${ref}`);
    assert.deepEqual(resolved, [...new Set(resolved)].sort());
  }
});

const openbaoCluster = (spec) =>
  `apiVersion: openbao.org/v1alpha1\nkind: OpenBaoCluster\nspec:\n${spec}`;
const renderWithEnv = (name, env) => (spec) =>
  spec.name === name
    ? renderDeployment(name === "openbao-operator" ? "openbao-operator-controller" : name, env)
    : fakeRender(spec);

test("explicit OpenBao images override defaults; self-init honors an explicit image or repository", () => {
  const cluster = openbaoCluster(
    "  image: registry.example/bao:custom\n  selfInit:\n    enabled: true\n",
  );
  for (const [env, expected] of [
    [{ OPERATOR_INIT_IMAGE: "registry.example/init:custom" }, "registry.example/init:custom"],
    [
      { ...baoEnv, OPERATOR_INIT_IMAGE_REPOSITORY: "registry.example/init" },
      "registry.example/init:0.6.1",
    ],
  ]) {
    const refs = workloadReferences("sandbox", renderWithEnv("openbao-operator", env), cluster);
    assert(refs.includes("registry.example/bao:custom"));
    assert(refs.includes(expected));
    assert(
      !refs.some(
        (ref) =>
          ref.startsWith("openbao/openbao:") || ref.startsWith("ghcr.io/kubebao/openbao-init:"),
      ),
    );
  }
});

test("cannot fingerprint unresolved workloads, renders or operator defaults", () => {
  assert.throws(
    () =>
      inputsFingerprint(
        inputs,
        (ref) => (ref === controllerImage("cert-manager") ? "unresolved" : hash(ref)),
        fakeRender,
      ),
    /Missing immutable identifier/,
  );
  assert.throws(
    () =>
      inputsFingerprint(inputs, hash, () => {
        throw Error("render failed");
      }),
    /render failed/,
  );
  assert.throws(() => inputsFingerprint(inputs, hash, () => ""), /No workload images rendered/);
  assert.throws(() => inputsFingerprint(inputs, hash, () => "bad YAML"), /invalid Kubernetes kind/);
  for (const key of Object.keys(proxyEnv)) {
    assert.throws(
      () => workloadReferences("sandbox", renderWithEnv("kgateway", { ...proxyEnv, [key]: "" })),
      /Missing kgateway/,
    );
  }
  assert.throws(
    () =>
      workloadReferences(
        "sandbox",
        fakeRender,
        openbaoCluster("  selfInit:\n    enabled: false\n"),
      ),
    /requires spec.image or spec.version/,
  );
  assert.throws(
    () => workloadReferences("sandbox", renderWithEnv("openbao-operator", {})),
    /Missing OpenBao OPERATOR_VERSION/,
  );
});

test("checked-in CNPG clusters require a spec imageName and bind its unquoted OCI ref", () => {
  const cnpg = 'apiVersion: "postgresql.cnpg.io/v1"\nkind: Cluster\nspec:\n';
  assert.deepEqual(manifestImageReferences(`${cnpg}  imageName: '${postgresImage}' # operand\n`), [
    postgresImage,
  ]);
  assert.throws(
    () => manifestImageReferences(`${cnpg}  instances: 1\n`),
    /CNPG Cluster requires spec.imageName/,
  );
});

test("extracts distinct workload images, not CRD or ConfigMap examples, templates or local builds", () => {
  const manifests = `
apiVersion: apps/v1
kind: Deployment
spec:
  template:
    spec:
      containers:
        - image: "quay.io/example/controller:v1"
        - image: '{{ .Values.sidecar.image }}'
        - image: "not an image"
        - image: localhost/teck/built:local
---
apiVersion: batch/v1
kind: Job
spec:
  template:
    spec:
      containers:
        - name: task
          image: busybox:1.37.0 # test image
        - image: quay.io/example/controller:v1
---
apiVersion: v1
kind: ConfigMap
data:
  image: ignored:tag
---
apiVersion: apiextensions.k8s.io/v1
kind: CustomResourceDefinition
spec:
  image: ignored:tag
`;
  assert.deepEqual(extractWorkloadImages(manifests), [
    "busybox:1.37.0",
    "quay.io/example/controller:v1",
  ]);
  assert.throws(
    () => extractWorkloadImages("kind: Pod\nspec:\n  image: invalid@sha256:no\n"),
    /Invalid OCI image reference/,
  );
});

test("digest-pinned workload references resolve without a registry request", () => {
  const id = hash("OCI manifest");
  for (const image of ["quay.io/cilium/cilium:v1.20.4", "quay.io/cilium/cilium"]) {
    assert.equal(resolveMaterial(`${image}@sha256:${id}`), id);
  }
  assert.throws(
    () => resolveMaterial("quay.io/cilium/cilium:v1.20.4@sha256:abc"),
    /Invalid OCI image reference/,
  );
});
