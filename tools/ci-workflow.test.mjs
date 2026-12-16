import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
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
      ["fast", "identity", "images"].includes(name) ? "scope" : ["scope", "identity"],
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
    "bun run test:tooling",
    "dotnet restore Teck.Cloud.slnx --locked-mode",
  ];
  assert.deepEqual(
    workflow.jobs.fast.steps.map((step) => step.run).filter((run) => order.includes(run)),
    order,
  );
});

test("only main pushes check reuse; selected fresh modes must execute and propagate failure", () => {
  const job = workflow.jobs.kubernetes;
  assert.equal(job.name, `Kubernetes E2E (\${{ matrix.mode }})`);
  assert.equal(job.if, "needs.scope.outputs.kubernetes == 'true'");
  assert.deepEqual(job.permissions, { contents: "read", actions: "read", "pull-requests": "read" });
  assert(!job["continue-on-error"]);
  const [checkout, node, reuse, inputs] = job.steps;
  assert.equal(checkout.with["fetch-depth"], 0);
  assert.equal(checkout.with["persist-credentials"], false);
  assert.equal(node.with["node-version-file"], ".node-version");
  assert.equal(reuse.id, "kind_reuse");
  assert.equal(reuse.if, "github.event_name == 'push' && github.ref == 'refs/heads/main'");
  assert.equal(reuse.run, "node tools/merged-kind.mjs reuse");
  assert.equal(reuse.env.GH_TOKEN, `\${{ github.token }}`);
  const pr =
    "github.event_name == 'pull_request' && github.base_ref == 'main' && github.event.pull_request.head.repo.full_name == github.repository";
  assert.equal(inputs.if, pr);
  const selected = job.steps.findIndex((step) => step.name === "Selected Kubernetes E2E");
  const fresh = job.steps.slice(4, selected + 1);
  for (const step of fresh) {
    assert.equal(step.if, "steps.kind_reuse.outputs.reused != 'true'");
    assert(!step["continue-on-error"]);
  }
  assert(fresh.some((step) => step.with?.name === `\${{ needs.identity.outputs.archive }}`));
  assert(fresh.some((step) => step.run?.includes("docker load")));
  assert.match(job.steps[selected].run, /bun run test:kubernetes .*--report-xunit-ctrf/);
  assert.match(job.steps[selected].run, /node tools\/merged-kind.mjs result/);
  const [record, upload, diagnostics] = job.steps.slice(selected + 1);
  assert.equal(record.if, `success() && steps.kind_tests.outcome == 'success' && ${pr}`);
  assert.equal(record.name, `Record KIND evidence for \${{ github.ref }} at \${{ github.sha }}`);
  assert.equal(record.run, "node tools/merged-kind.mjs record");
  assert.equal(upload.if, "success() && steps.kind_evidence.outcome == 'success'");
  assert.equal(upload.name, `Upload KIND evidence \${{ steps.kind_evidence.outputs.sha256 }}`);
  assert.deepEqual(upload.with, {
    name: `\${{ steps.kind_evidence.outputs.name }}`,
    path: `\${{ runner.temp }}/kind-evidence.json`,
    "if-no-files-found": "error",
    "retention-days": 7,
  });
  assert.equal(diagnostics.if, "always()");
  assert.match(diagnostics.with.name, /^verification-kubernetes-/);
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
    "quality",
    "dependencies",
    "codeql",
    "configuration",
    "kubernetes-manifests",
    "dependency-review",
  ]);
  const [gate] = jobs.gate.steps;
  assert.equal(gate.env.KUBERNETES, `\${{ needs.kubernetes-manifests.result }}`);
  for (const EVENT of ["pull_request", "push"]) {
    for (const KUBERNETES of ["success", "failure", "cancelled", "skipped"]) {
      const env = {
        ...process.env,
        EVENT,
        KUBERNETES,
        QUALITY: "success",
        DEPENDENCIES: "success",
        CODEQL: "success",
        CONFIGURATION: "success",
        REVIEW: EVENT === "pull_request" ? "success" : "skipped",
      };
      const result = spawnSync("bash", ["-ec", gate.run], { env });
      assert.equal(result.status, KUBERNETES === "success" ? 0 : 1);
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
