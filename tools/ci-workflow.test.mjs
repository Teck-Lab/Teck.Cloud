import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { parse } from "yaml";
import { requiredJobs, verifyCiResults } from "./check-ci-results.mjs";

const success = () => Object.fromEntries(requiredJobs.map((name) => [name, { result: "success" }]));
const workflow = parse(
  fs.readFileSync(new URL("../.github/workflows/ci.yml", import.meta.url), "utf8"),
);

function fullIntegrationStep() {
  const step = workflow.jobs.fast.steps.find(
    (candidate) => candidate.name === "Run full integration suites",
  );
  assert.ok(step, "fast lane must run the full integration suites");
  return step;
}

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
    assert.equal(workflow.jobs[name].needs, "scope");
    assert.equal(workflow.jobs[name].env.NX_BASE, `\${{ needs.scope.outputs.base }}`);
    assert.equal(workflow.jobs[name].env.NX_HEAD, `\${{ needs.scope.outputs.head }}`);
  }
  assert.deepEqual(workflow.jobs.kubernetes.strategy.matrix.mode, ["full", "sandbox"]);
  assert.equal(workflow.jobs.kubernetes.strategy["fail-fast"], false);
  assert.equal(workflow.jobs.kubernetes.env.TECK_KIND_MODE, `\${{ matrix.mode }}`);
});

test("gate accepts successful lanes, including a valid no-op affected selection", () => {
  const results = success();
  results.aspire.outputs = { affected: "[]" };
  verifyCiResults(results);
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

test("fast lane owns full integration execution without a coverage job", () => {
  assert.equal(workflow.jobs.fast["timeout-minutes"], 60);
  assert.equal(workflow.jobs.coverage, undefined);

  const integration = fullIntegrationStep();
  assert.equal(integration.if, "needs.scope.outputs.source-changed == 'true'");
  for (const fragment of [
    "tests/integration/Commerce.IntegrationTests",
    "tests/integration/SharedKernel.Persistence.IntegrationTests",
    "tests/integration/SharedKernel.Infrastructure.IntegrationTests",
    "commerce-backend-integration",
    "--parallel=1",
    "--skipNxCache",
    "--outputStyle=stream",
  ]) {
    assert.ok(integration.run.includes(fragment), `integration run must include ${fragment}`);
  }

  const chromium = workflow.jobs.fast.steps.find(
    (candidate) =>
      candidate.name === "Install browser when static handler verification is affected",
  );
  assert.equal(chromium.env.SOURCE_CHANGED, `\${{ needs.scope.outputs.source-changed }}`);
  assert.ok(chromium.run.includes('[ "$SOURCE_CHANGED" = true ]'));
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

const commerceIntegrationRoot = "tests/integration/Commerce.IntegrationTests";
const persistenceIntegrationRoot = "tests/integration/SharedKernel.Persistence.IntegrationTests";
const infrastructureIntegrationRoot =
  "tests/integration/SharedKernel.Infrastructure.IntegrationTests";

const approvedIntegrationProjects = [
  { name: "commerce-backend-integration", root: commerceIntegrationRoot },
  { name: "SharedKernel.Persistence.IntegrationTests", root: persistenceIntegrationRoot },
  { name: "SharedKernel.Infrastructure.IntegrationTests", root: infrastructureIntegrationRoot },
];
const unrelatedIntegrationProject = {
  name: "unrelated-integration",
  root: "tests/integration/Unrelated.IntegrationTests",
};
const approvedIntegrationNames = approvedIntegrationProjects.map(({ name }) => name);

const integrationResolverStub = `
import fs from "node:fs";
import path from "node:path";

const args = process.argv.slice(2);
const environment = (name, fallback) => process.env[name] ?? fallback;
const fail = (message, status) => {
  fs.writeSync(2, message + "\\n");
  process.exit(status);
};

if (args[0] !== "run" || args[1] !== "nx") {
  fail("stub bun received an unexpected command: " + args.join(" "), 90);
}

if (args[2] === "show" && args[3] === "projects") {
  if (!args.includes("--with-target=test:integration") || !args.includes("--json")) {
    fail("stub Nx project enumeration is missing its target or JSON flag", 91);
  }
  const status = Number(environment("STUB_NX_ENUMERATE_STATUS", "0"));
  if (status !== 0) {
    fail("stub Nx project enumeration failed", status);
  }
  fs.writeSync(1, environment("STUB_NX_ENUMERATE_JSON", "[]"));
  process.exit(0);
}

if (args[2] === "show" && args[3] === "project") {
  if (!args.includes("--json")) {
    fail("stub Nx project lookup is missing its JSON flag", 91);
  }
  const name = args[4];
  const file = path.join(environment("STUB_NX_PROJECTS_DIR", "."), name + ".json");
  if (!fs.existsSync(file)) {
    fail("stub Nx project lookup failed: " + name, Number(environment("STUB_NX_PROJECT_STATUS", "1")));
  }
  fs.writeSync(1, fs.readFileSync(file, "utf8"));
  process.exit(0);
}

if (args[2] === "run-many") {
  fs.writeFileSync(environment("STUB_NX_RUN_LOG", "run-many.log"), JSON.stringify(args) + "\\n");
  process.exit(0);
}

fail("stub bun received an unexpected Nx command: " + args.join(" "), 90);
`;

function shellQuote(value) {
  return `'${value.replaceAll("'", `'\\''`)}'`;
}

function executeIntegrationResolver({
  projects,
  documents,
  enumerateStatus = 0,
  enumerateJson = JSON.stringify(projects),
}) {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), "teck-ci-integration-resolver-"));
  try {
    const binDirectory = path.join(directory, "bin");
    const projectDirectory = path.join(directory, "projects");
    fs.mkdirSync(binDirectory);
    fs.mkdirSync(projectDirectory);
    const stubPath = path.join(directory, "stub-bun.mjs");
    fs.writeFileSync(stubPath, integrationResolverStub);
    fs.writeFileSync(
      path.join(binDirectory, "bun"),
      `#!/bin/sh\nexec ${shellQuote(process.execPath)} ${shellQuote(stubPath)} "$@"\n`,
      { mode: 0o755 },
    );
    for (const document of documents) {
      fs.writeFileSync(
        path.join(projectDirectory, `${document.name}.json`),
        document.json ?? JSON.stringify({ name: document.name, root: document.root }),
      );
    }
    const scriptPath = path.join(directory, "resolver.sh");
    fs.writeFileSync(scriptPath, fullIntegrationStep().run);
    const runLog = path.join(directory, "run-many.log");
    const result = spawnSync("bash", [scriptPath], {
      encoding: "utf8",
      timeout: 60_000,
      env: {
        ...process.env,
        PATH: `${binDirectory}${path.delimiter}${process.env.PATH ?? ""}`,
        STUB_NX_ENUMERATE_JSON: enumerateJson,
        STUB_NX_ENUMERATE_STATUS: String(enumerateStatus),
        STUB_NX_PROJECTS_DIR: projectDirectory,
        STUB_NX_RUN_LOG: runLog,
      },
    });
    return {
      result,
      runMany: fs.existsSync(runLog) ? fs.readFileSync(runLog, "utf8") : null,
    };
  } finally {
    fs.rmSync(directory, { recursive: true, force: true });
  }
}

function assertResolverFailure(execution, diagnostic) {
  assert.equal(
    execution.result.error,
    undefined,
    "bash is required to execute the CI integration resolver",
  );
  assert.notEqual(execution.result.status, 0, execution.result.stdout);
  assert.match(execution.result.stderr, diagnostic);
  assert.equal(execution.runMany, null, "failed resolution must not start an integration target");
}

test("full integration resolver selects the approved projects in order", () => {
  const jq = spawnSync("jq", ["--version"], { encoding: "utf8" });
  assert.equal(jq.error, undefined, "jq is required to execute the CI integration resolver");
  const { result, runMany } = executeIntegrationResolver({
    projects: [...approvedIntegrationNames, unrelatedIntegrationProject.name],
    documents: [...approvedIntegrationProjects, unrelatedIntegrationProject],
  });
  assert.equal(result.status, 0, result.stderr);
  assert.deepEqual(JSON.parse(runMany), [
    "run",
    "nx",
    "run-many",
    "-t",
    "test:integration",
    "-p",
    "commerce-backend-integration",
    "SharedKernel.Persistence.IntegrationTests",
    "SharedKernel.Infrastructure.IntegrationTests",
    "--parallel=1",
    "--skipNxCache",
    "--outputStyle=stream",
  ]);
});

test("full integration resolver fails before running targets when enumeration fails", () => {
  const execution = executeIntegrationResolver({
    projects: approvedIntegrationNames,
    documents: [...approvedIntegrationProjects, unrelatedIntegrationProject],
    enumerateStatus: 2,
  });
  assertResolverFailure(execution, /Failed to enumerate test:integration projects\./u);
});

test("full integration resolver fails when the enumeration is not a project-name array", () => {
  for (const enumerateJson of [
    "not-json",
    JSON.stringify({ projects: approvedIntegrationNames }),
  ]) {
    const execution = executeIntegrationResolver({
      projects: approvedIntegrationNames,
      documents: [...approvedIntegrationProjects, unrelatedIntegrationProject],
      enumerateJson,
    });
    assertResolverFailure(
      execution,
      /Expected the test:integration enumeration to be a JSON array of project names\./u,
    );
  }
});

test("full integration resolver fails when a project lookup command fails", () => {
  const execution = executeIntegrationResolver({
    projects: [...approvedIntegrationNames, unrelatedIntegrationProject.name],
    documents: approvedIntegrationProjects,
  });
  assertResolverFailure(
    execution,
    /Failed to read the Nx project configuration for 'unrelated-integration'\./u,
  );
});

test("full integration resolver fails when a project root cannot be parsed", () => {
  const execution = executeIntegrationResolver({
    projects: [...approvedIntegrationNames, unrelatedIntegrationProject.name],
    documents: [
      ...approvedIntegrationProjects,
      { name: unrelatedIntegrationProject.name, json: '{"name":"unrelated-integration"}' },
    ],
  });
  assertResolverFailure(
    execution,
    /Failed to read a string root for Nx project 'unrelated-integration'\./u,
  );
});

test("full integration resolver fails when an approved root has no project", () => {
  const execution = executeIntegrationResolver({
    projects: approvedIntegrationNames.filter(
      (name) => name !== "SharedKernel.Persistence.IntegrationTests",
    ),
    documents: [
      approvedIntegrationProjects[0],
      approvedIntegrationProjects[2],
      unrelatedIntegrationProject,
    ],
  });
  assertResolverFailure(
    execution,
    /No test:integration project is rooted at tests\/integration\/SharedKernel\.Persistence\.IntegrationTests\./u,
  );
});

test("full integration resolver fails on duplicate project roots", () => {
  const duplicate = {
    name: "duplicate-commerce-integration",
    root: commerceIntegrationRoot,
  };
  const execution = executeIntegrationResolver({
    projects: [...approvedIntegrationNames, unrelatedIntegrationProject.name, duplicate.name],
    documents: [...approvedIntegrationProjects, unrelatedIntegrationProject, duplicate],
  });
  assertResolverFailure(
    execution,
    /Duplicate test:integration project root 'tests\/integration\/Commerce\.IntegrationTests'/u,
  );
});

test("full integration resolver rejects an unexpected Commerce project name", () => {
  const unexpectedCommerce = { name: "commerce-integration", root: commerceIntegrationRoot };
  const execution = executeIntegrationResolver({
    projects: [
      unexpectedCommerce.name,
      approvedIntegrationProjects[1].name,
      approvedIntegrationProjects[2].name,
      unrelatedIntegrationProject.name,
    ],
    documents: [
      unexpectedCommerce,
      approvedIntegrationProjects[1],
      approvedIntegrationProjects[2],
      unrelatedIntegrationProject,
    ],
  });
  assertResolverFailure(
    execution,
    /Expected Commerce integration project commerce-backend-integration; found commerce-integration/u,
  );
});
