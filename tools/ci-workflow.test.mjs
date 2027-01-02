import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";
import { requiredJobs, selectedJobs, verifyCiResults } from "./check-ci-results.mjs";

function success() {
  const results = Object.fromEntries(requiredJobs.map((name) => [name, { result: "success" }]));
  results.scope.outputs = Object.fromEntries(selectedJobs.map((name) => [name, "true"]));
  return results;
}
const workflow = parse(
  fs.readFileSync(new URL("../.github/workflows/ci.yml", import.meta.url), "utf8"),
);

test("required check preserves its name and includes every parallel lane", () => {
  assert.equal(workflow.jobs.check.name, "Affected checks");
  assert.equal(workflow.jobs.check.if, "always()");
  assert.deepEqual([...workflow.jobs.check.needs].sort(), [...requiredJobs].sort());
  assert.deepEqual(
    Object.keys(workflow.jobs)
      .filter((name) => name !== "check")
      .sort(),
    [...requiredJobs].sort(),
  );
  for (const name of requiredJobs.filter((name) => name !== "scope")) {
    assert.deepEqual(
      workflow.jobs[name].needs,
      ["fast", "unit", "identity", "images"].includes(name) ? "scope" : ["scope", "identity"],
    );
    if (name === "identity") continue;
    assert.equal(workflow.jobs[name].env.NX_BASE, `\${{ needs.scope.outputs.base }}`);
    assert.equal(workflow.jobs[name].env.NX_HEAD, `\${{ needs.scope.outputs.head }}`);
  }
  assert.equal(
    workflow.jobs.kubernetes.strategy.matrix.mode,
    `\${{ fromJSON(needs.scope.outputs.modes) }}`,
  );
  assert.equal(workflow.jobs.kubernetes.strategy["fail-fast"], false);
  assert.equal(workflow.jobs.kubernetes.env.TECK_KIND_MODE, `\${{ matrix.mode }}`);
});

test("queue selection and downstream Nx jobs compare the entire merge group", () => {
  const { outputs, steps } = workflow.jobs.scope;
  assert.equal(steps.find((s) => s.id === "shas").if, "github.event_name != 'merge_group'");
  const { env } = steps.find((s) => s.id === "plan");
  assert.equal(env.NX_BASE, `\${{ github.event.merge_group.base_sha || steps.shas.outputs.base }}`);
  assert.equal(env.NX_HEAD, `\${{ github.event.merge_group.head_sha || steps.shas.outputs.head }}`);
  assert.equal(outputs.base, env.NX_BASE);
  assert.equal(outputs.head, env.NX_HEAD);
});

test("fast CI requires the shared affected contract command", () => {
  const checks = workflow.jobs.fast.steps.filter((step) => step.run === "bun run verify:contracts");
  assert.equal(checks.length, 1);
  assert.equal(checks[0].if, undefined);
  assert.equal(checks[0]["continue-on-error"], undefined);
});

test("migration checks compare the PR or merge group to its actual destination", () => {
  const gate = workflow.jobs.fast.steps.find((step) => step.env?.TECK_MIGRATION_DIFF);
  assert.match(
    gate.env.TARGET,
    /pull_request\.base\.sha \|\| github\.event\.merge_group\.base_sha/,
  );
  assert.ok(gate.run.includes('git diff --no-renames --name-status "$TARGET" HEAD'));
  assert.match(gate.run, /--filter-class Commerce\.ArchitectureTests\.MigrationSourceTests/);
  assert.equal(gate.if, undefined);
  assert.equal(gate["continue-on-error"], undefined);
});

test("OpenSpec validation is mandatory on every PR, merge group and main push", () => {
  assert.equal(workflow.on.pull_request, null);
  assert.deepEqual(workflow.on.merge_group, { types: ["checks_requested"] });
  assert.deepEqual(workflow.on.push.branches, ["main"]);
  const { fast } = workflow.jobs;
  const checks = fast.steps.filter((step) => step.run === "bun run verify:openspec");
  assert.equal(checks.length, 1);
  for (const entry of [fast, checks[0]]) {
    assert.equal(entry.if, undefined);
    assert.equal(entry["continue-on-error"], undefined);
  }

  const { scripts } = JSON.parse(
    fs.readFileSync(new URL("../package.json", import.meta.url), "utf8"),
  );
  assert.equal(
    scripts["verify:openspec"],
    "openspec validate --all --strict --no-interactive && openspec validate --archived --strict --no-interactive",
  );
});

test("dispatch and target are passed as data; fast checks precede restore", () => {
  const { kind_mode } = workflow.on.workflow_dispatch.inputs;
  assert.equal(kind_mode.type, "choice");
  assert.equal(kind_mode.required, true);
  assert.equal(kind_mode.default, "full");
  assert.deepEqual(kind_mode.options, ["sandbox", "full", "both"]);
  assert.match(workflow.concurrency.group, /github\.event_name/);
  const plan = workflow.jobs.scope.steps.find((step) => step.id === "plan");
  assert.equal(plan.env.GITHUB_EVENT_NAME, `\${{ github.event_name }}`);
  assert.equal(plan.env.GITHUB_BASE_REF, `\${{ github.base_ref }}`);
  assert.equal(plan.env.TECK_CI_KIND_MODE, `\${{ inputs.kind_mode }}`);
  assert.equal(plan.run, "node tools/ci-scope.mjs");
  const order = [
    "bun install --frozen-lockfile",
    "bun run check",
    "bun run verify:openspec",
    "bun run nx affected -t test:tooling --parallel=2",
    "dotnet restore Teck.Cloud.slnx --locked-mode",
  ];
  assert.deepEqual(
    workflow.jobs.fast.steps.map((step) => step.run).filter((run) => order.includes(run)),
    order,
  );
});

test("every selected mode runs fresh with verified tools and propagates failure", () => {
  const job = workflow.jobs.kubernetes;
  assert.equal(job.name, `Kubernetes E2E (\${{ matrix.mode }})`);
  assert.equal(job.if, "needs.scope.outputs.kubernetes == 'true'");
  assert.deepEqual(workflow.permissions, { contents: "read" });
  assert.equal(job.permissions, undefined);
  assert.equal(job["continue-on-error"], undefined);
  const action = (name) => job.steps.find((step) => step.uses?.startsWith(`${name}@`));
  const named = (name) => job.steps.find((step) => step.name === name);
  const checkout = action("actions/checkout");
  const node = action("actions/setup-node");
  const bun = action("oven-sh/setup-bun");
  const dotnet = action("actions/setup-dotnet");
  const install = named("Install pinned workspace dependencies");
  const restore = named("Restore .NET projects");
  const download = action("actions/download-artifact");
  const load = named("Load the shared Keycloak image");
  const baseline = named("Materialize the first-run empty-tree baseline");
  const tools = named("Install pinned KIND, kubectl and Helm");
  const selected = named("Selected Kubernetes E2E");
  const diagnostics = named("Upload verification evidence");
  let previous = -1;
  for (const step of [
    checkout,
    node,
    bun,
    dotnet,
    install,
    restore,
    download,
    load,
    baseline,
    tools,
    selected,
    diagnostics,
  ]) {
    const index = job.steps.indexOf(step);
    assert(index > previous, `Missing or out-of-order step: ${step?.name ?? step?.uses}`);
    previous = index;
    assert.equal(step.if, step === diagnostics ? "always()" : undefined);
    assert.equal(step["continue-on-error"], undefined);
  }
  assert.equal(checkout.with["fetch-depth"], 0);
  assert.equal(checkout.with["persist-credentials"], false);
  assert.equal(node.with["node-version-file"], ".node-version");
  assert.equal(bun.with["bun-version-file"], "package.json");
  assert.equal(dotnet.with["global-json-file"], "global.json");
  assert.equal(install.run, "bun install --frozen-lockfile");
  assert.equal(restore.run, "dotnet restore Teck.Cloud.slnx --locked-mode");
  assert.equal(download.with.name, `\${{ needs.identity.outputs.archive }}`);
  assert.equal(download.with.path, `\${{ runner.temp }}/identity`);
  assert.equal(load.run, 'docker load -i "$RUNNER_TEMP/identity/keycloak.tar"');
  assert.equal(baseline.run, "git hash-object -w -t tree --stdin < /dev/null");
  assert.deepEqual(
    job.steps.filter((step) => step.run?.includes("sha256sum --check")),
    [tools],
  );
  assert.match(tools.run, /v0\.33\.0\/kind-linux-amd64\.sha256sum/);
  assert.match(tools.run, /v1\.37\.2\/bin\/linux\/amd64\/kubectl\.sha256/);
  assert.match(tools.run, /helm-v4\.1\.4-linux-amd64\.tar\.gz\.sha256sum/);
  const checks = tools.run.split("\n").filter((line) => line.includes("sha256sum --check"));
  for (const checksum of ["kind.sha256sum", "kubectl.sha256", "helm.sha256sum"]) {
    assert(checks.some((line) => line.includes(checksum)));
  }
  assert.match(tools.run, /echo "\$RUNNER_TEMP" >> "\$GITHUB_PATH"/);
  assert.deepEqual(selected.run.trim().split("\n"), [
    'mkdir "$RUNNER_TEMP/kind-results"',
    'bash tools/with-dhi.sh bun run test:kubernetes --args="--no-build --no-restore --results-directory $RUNNER_TEMP/kind-results --report-xunit-ctrf --report-xunit-ctrf-filename tests.json"',
    "node tools/merged-kind.mjs result",
  ]);
  assert.match(diagnostics.uses, /^actions\/upload-artifact@/);
  assert.equal(
    diagnostics.with.name,
    `verification-kubernetes-\${{ matrix.mode }}-\${{ github.sha }}`,
  );
  assert.equal(diagnostics.with["retention-days"], 7);
  assert.equal(diagnostics.with["if-no-files-found"], "ignore");
  assert(diagnostics.with.path.split("\n").includes(`\${{ runner.temp }}/kind-results/`));
});

test("static Wolverine verification consumes the shared Keycloak image without rebuilding it", () => {
  const job = workflow.jobs.static;
  assert.ok(job.needs.includes("identity"));
  const download = job.steps.findIndex(
    (step) => step.name === "Download the shared Keycloak image",
  );
  const load = job.steps.findIndex((step) => step.name === "Load the shared Keycloak image");
  const verify = job.steps.findIndex((step) => step.name === "Affected static Wolverine handlers");
  assert.ok(download >= 0 && download < load && load < verify);
  assert.equal(job.steps[download].with.name, `\${{ needs.identity.outputs.archive }}`);
  assert.equal(job.steps[load].run, 'docker load -i "$RUNNER_TEMP/identity/keycloak.tar"');
  const script = fs.readFileSync(new URL("./verify-wolverine-static.mjs", import.meta.url), "utf8");
  assert.doesNotMatch(script, /keycloak-theme\/image\/build\.mjs|docker build/);
});

test("only steps building or pulling DHI images receive the registry secrets", () => {
  const security = parse(
    fs.readFileSync(new URL("../.github/workflows/security.yml", import.meta.url), "utf8"),
  );
  for (const [file, job, command, condition] of [
    [
      workflow,
      "identity",
      "node src/apps/keycloak-theme/image/build.mjs",
      "steps.candidate.outputs.kind == 'build'",
    ],
    [workflow, "backend", "node tools/backend-tests.mjs", undefined],
    [workflow, "images", `bun run nx run "\${PROJECT}:container:build"`, undefined],
    [workflow, "static", "bun run nx affected -t verify:static --parallel=1", undefined],
    [workflow, "kubernetes", "bun run test:kubernetes", undefined],
    [security, "images", 'node "$BUILD_SCRIPT"', "needs.scope.outputs.image_matrix != '[]'"],
  ]) {
    const steps = file.jobs[job].steps;
    const build = steps.find((step) => step.run?.includes(`bash tools/with-dhi.sh ${command}`));
    assert.ok(build, job);
    assert.equal(build.if, condition);
    assert.deepEqual(build.env, {
      DHI_USERNAME: `\${{ secrets.DHI_USERNAME }}`,
      DHI_PASSWORD: `\${{ secrets.DHI_PASSWORD }}`,
    });
    assert(!build["continue-on-error"]);
    if (condition)
      assert(steps.indexOf(build) < steps.findIndex((s) => /docker save|trivy" image/.test(s.run)));
  }
  assert.equal(JSON.stringify(workflow).match(/secrets\.DHI_/g)?.length, 12);
  assert.equal(JSON.stringify(security).match(/secrets\.DHI_/g)?.length, 2);
});

test("DHI credentials are required, isolated from the builder and cleaned up on failure", () => {
  const probe = `
    docker() {
      [[ "$*" == "login dhi.io --username ci-reader --password-stdin" ]] || return 42
      [[ $(cat) == "dummy token" ]] || return 43
      touch "$DOCKER_CONFIG/config.json"
      return "$LOGIN_STATUS"
    }
    node() {
      [[ "$*" == "src/apps/keycloak-theme/image/build.mjs" ]] || return 44
      [[ -f "$DOCKER_CONFIG/config.json" && -z \${DHI_USERNAME+x} && -z \${DHI_PASSWORD+x} ]] || return 45
      echo build
      return "$BUILD_STATUS"
    }
    source tools/with-dhi.sh node src/apps/keycloak-theme/image/build.mjs
  `;
  for (const [username, password, login, build, expected] of [
    ["", "dummy token", 0, 0, 1],
    ["ci-reader", "", 0, 0, 1],
    ["ci-reader", "dummy token", 7, 0, 7],
    ["ci-reader", "dummy token", 0, 8, 8],
    ["ci-reader", "dummy token", 0, 0, 0],
  ]) {
    const temp = fs.mkdtempSync(path.join(os.tmpdir(), "dhi-test-"));
    const result = spawnSync("bash", ["-c", probe], {
      encoding: "utf8",
      env: {
        ...process.env,
        RUNNER_TEMP: temp.replaceAll("\\", "/"),
        DHI_USERNAME: username,
        DHI_PASSWORD: password,
        LOGIN_STATUS: String(login),
        BUILD_STATUS: String(build),
      },
    });
    fs.rmdirSync(temp);
    assert.equal(result.status, expected, result.stderr);
    assert.equal(result.stdout.includes("build"), Boolean(username && password && !login));
    assert.doesNotMatch(result.stdout + result.stderr, /dummy token/);
  }
});

test("KIND runs fresh without reuse authority or receipts", () => {
  const { kubernetes, identity } = workflow.jobs;
  assert.doesNotMatch(
    JSON.stringify(kubernetes),
    /GH_TOKEN|KEYCLOAK_IMAGE_ID|kind_(?:inputs|reuse|evidence)|reused|(?:Record|Upload) KIND evidence/i,
  );
  for (const job of Object.values(workflow.jobs)) {
    for (const step of job.steps) {
      assert.doesNotMatch(step.run ?? "", /merged-kind\.mjs\s+(?:reuse|inputs|record)\b/);
    }
  }
  assert.deepEqual(identity.outputs, { archive: `\${{ steps.identity.outputs.archive }}` });
  for (const step of identity.steps) assert.doesNotMatch(step.run ?? "", /image_id/);
});

test("affected builds and Trivy fan out by image and keep the two required checks", () => {
  const { jobs } = parse(
    fs.readFileSync(new URL("../.github/workflows/security.yml", import.meta.url), "utf8"),
  );
  const ci = workflow.jobs.images;
  assert.equal(ci.if, "needs.scope.outputs.images == 'true'");
  assert.equal(ci.strategy.matrix.project, `\${{ fromJSON(needs.scope.outputs.image_projects) }}`);
  assert.equal(ci.env.PROJECT, `\${{ matrix.project }}`);
  assert.equal(
    workflow.jobs.scope.outputs.image_projects,
    `\${{ steps.plan.outputs.image_projects }}`,
  );
  assert.equal(jobs.scope.outputs.image_matrix, `\${{ steps.selection.outputs.matrix }}`);
  assert.match(jobs.images.strategy.matrix.include, /needs.scope.outputs.image_matrix/);
  assert.equal(jobs.images.env.IMAGE, `\${{ matrix.image }}`);
  assert.equal(jobs.images.env.BUILD_SCRIPT, `\${{ matrix.script }}`);
  for (const job of [ci, jobs.images]) {
    assert.equal(job.strategy["fail-fast"], false);
    assert.equal(job.strategy["max-parallel"], 4);
    assert.match(
      job.steps.find((step) => step.uses?.startsWith("actions/upload-artifact")).with.name,
      /matrix\./,
    );
  }
  const scan = jobs.images.steps.find((step) => step.run?.includes('trivy" image'));
  assert.equal(scan.if, "needs.scope.outputs.image_matrix != '[]'");
  assert.match(scan.run, /--image-src docker.*--severity HIGH,CRITICAL/);
  assert.match(scan.run, /--exit-code 1.*"\$IMAGE"/);
  assert.match(scan.run, /exit 1/);
});

test("unit and integration selections are independent and every selected project has a runner", () => {
  const { unit, backend, scope } = workflow.jobs;
  assert.equal(unit.needs, "scope");
  assert.equal(unit.if, "needs.scope.outputs.unit == 'true'");
  assert.equal(backend.if, "needs.scope.outputs.backend == 'true'");
  assert.equal(scope.outputs.unit, `\${{ steps.plan.outputs.unit }}`);
  assert.equal(scope.outputs.backend, `\${{ steps.plan.outputs.backend }}`);
  assert.equal(scope.outputs.unit_projects, `\${{ steps.plan.outputs.unit_projects }}`);
  assert.equal(
    scope.outputs.integration_projects,
    `\${{ steps.plan.outputs.integration_projects }}`,
  );
  assert.equal(
    unit.steps.find((s) => s.name === "Run unit tests").env.TECK_CI_UNIT_PROJECTS,
    `\${{ needs.scope.outputs.unit_projects }}`,
  );
  assert.equal(backend.strategy["fail-fast"], false);
  assert.equal(
    backend.strategy.matrix.project,
    `\${{ fromJSON(needs.scope.outputs.integration_projects) }}`,
  );
  assert.equal(backend.env.PROJECT, `\${{ matrix.project }}`);
  assert.match(scope.outputs.lightweight, /steps.plan.outputs.toolingOnly/);
  const fast = workflow.jobs.fast.steps;
  assert.equal(
    fast.find((step) => step.run === "bun run nx affected -t test:tooling --parallel=2").if,
    undefined,
  );
  assert.equal(
    fast.find((step) => step.name === "Restore .NET projects").if,
    "needs.scope.outputs.lightweight != 'true'",
  );
  const commands = (job) => job.steps.map((step) => step.run).join("\n");
  assert.match(commands(unit), /dotnet restore Teck.Cloud.slnx --locked-mode/);
  assert.match(commands(unit), /dotnet build Teck.Cloud.slnx -c Release --no-restore/);
  assert.match(commands(unit), /exec node tools\/backend-tests.mjs --unit/);
  assert.match(commands(backend), /dotnet restore "\$PROJECT" --locked-mode/);
  assert.match(commands(backend), /dotnet build "\$PROJECT" -c Release --no-restore/);
  assert.match(
    commands(backend),
    /exec bash tools\/with-dhi\.sh node tools\/backend-tests.mjs "\$PROJECT"/,
  );
  assert.doesNotMatch(
    JSON.stringify(workflow.jobs),
    /coverage:incremental|coverage-ui|merged-coverage|--coverlet|coverage\.mjs/,
  );
  assert.match(
    backend.steps.find((s) => s.name === "Install Chromium for Keycloak integration").if,
    /SharedKernel.Infrastructure/,
  );
  for (const name of ["Download the shared Keycloak image", "Load the shared Keycloak image"]) {
    assert.match(backend.steps.find((step) => step.name === name).if, /SharedKernel.Persistence/);
  }
});

test("Kubeconform caches schemas for the installed Kubernetes version and always validates", () => {
  const { jobs } = parse(
    fs.readFileSync(new URL("../.github/workflows/security.yml", import.meta.url), "utf8"),
  );
  const { steps, env } = jobs["kubernetes-manifests"];
  const cache = steps.find((step) => step.uses?.startsWith("actions/cache@"));
  const scan = steps.find((step) => step.run?.includes('kubeconform" -strict'));
  const install = steps.find((step) => step.name === "Install pinned Kubernetes scanners");
  assert.ok(cache && steps.indexOf(cache) < steps.indexOf(scan));
  assert.equal(scan.if, "needs.scope.outputs.manifests == 'true'");
  assert.equal(cache.if, scan.if);
  assert.match(env.KUBERNETES_VERSION, /^\d+\.\d+\.\d+$/);
  assert.ok(install.run.includes(`release/v\${KUBERNETES_VERSION}/`));
  assert.ok(cache.with.key.includes("env.KUBERNETES_VERSION"));
  assert.ok(scan.run.includes('-kubernetes-version "$KUBERNETES_VERSION"'));
  assert.ok(scan.run.includes('-cache "$RUNNER_TEMP/kubeconform-schemas"'));
  assert.doesNotMatch(scan.run, /-ignore-missing-schemas|\|\|\s*true/);
});

test("native Security gate still requires the separate non-cluster manifest proof", () => {
  const { jobs } = parse(
    fs.readFileSync(new URL("../.github/workflows/security.yml", import.meta.url), "utf8"),
  );
  const manifests = jobs["kubernetes-manifests"];
  assert(!manifests.if && !manifests["continue-on-error"]);
  const commands = manifests.steps.map((step) => step.run).join("\n");
  for (const scanner of [
    'kubectl" kustomize',
    'kubeconform" -strict',
    'kubescape" scan',
    'kyverno" test',
    'kyverno" apply',
  ])
    assert(commands.includes(scanner));
  assert.equal(jobs.gate.name, "Security and quality gate");
  assert.equal(jobs.gate.if, "always()");
  assert.deepEqual(jobs.gate.needs, [
    "scope",
    "quality",
    "dependencies",
    "secrets-scan",
    "images",
    "codeql",
    "configuration",
    "kubernetes-manifests",
    "dependency-review",
  ]);
  const [gate] = jobs.gate.steps;
  assert.equal(gate.env.KUBERNETES, `\${{ needs.kubernetes-manifests.result }}`);
  for (const EVENT of ["pull_request", "merge_group", "push", "schedule", "workflow_dispatch"]) {
    for (const [job, status] of [
      ["KUBERNETES", "success"],
      ...["SCOPE", "SECRET_SCAN", "IMAGES", "DEPENDENCIES", "CONFIGURATION", "KUBERNETES"].flatMap(
        (id) => ["failure", "cancelled", "skipped"].map((value) => [id, value]),
      ),
    ]) {
      const env = {
        ...process.env,
        EVENT,
        KUBERNETES: "success",
        SCOPE: "success",
        SECRET_SCAN: "success",
        IMAGES: "success",
        QUALITY: "success",
        DEPENDENCIES: "success",
        CODEQL: "success",
        CONFIGURATION: "success",
        REVIEW: EVENT === "pull_request" ? "success" : "skipped",
        [job]: status,
      };
      const result = spawnSync("bash", ["-ec", gate.run], { env });
      assert.equal(result.status, status === "success" ? 0 : 1, `${EVENT} ${job} ${status}`);
    }
  }
});

test("gate permits only explicit skips, including when all optional jobs are unnecessary", () => {
  const results = success();
  verifyCiResults(results);
  for (const name of selectedJobs) {
    results.scope.outputs[name] = "false";
    results[name].result = "skipped";
  }
  verifyCiResults(results);
  delete results.scope.outputs.aspire;
  assert.throws(() => verifyCiResults(results));
});

test("gate rejects every unsuccessful, absent and unexpected lane", () => {
  for (const name of requiredJobs) {
    for (const result of ["failure", "cancelled", "skipped", undefined]) {
      const results = success();
      results[name] = { result };
      assert.throws(() => verifyCiResults(results));
    }
    const missing = success();
    delete missing[name];
    assert.throws(() => verifyCiResults(missing));
  }
  for (const results of [null, [], {}, { ...success(), unvalidated: { result: "success" } }]) {
    assert.throws(() => verifyCiResults(results));
  }
});

test("workflow invokes the tested gate and CLI fails closed on malformed data", () => {
  const step = workflow.jobs.check.steps.find(
    (candidate) => candidate.name === "Require every validation lane",
  );
  assert.equal(step.run, "node tools/check-ci-results.mjs");
  assert.equal(step.env.RESULTS, `\${{ toJSON(needs) }}`);
  for (const [input, expected] of [
    [JSON.stringify(success()), 0],
    ["{}", 1],
    ["null", 1],
    ["invalid", 1],
  ]) {
    const result = spawnSync(
      process.execPath,
      [fileURLToPath(new URL("./check-ci-results.mjs", import.meta.url))],
      {
        env: { ...process.env, RESULTS: input },
        encoding: "utf8",
      },
    );
    assert.equal(result.status, expected, result.stderr);
  }
});
