import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { cachedReport, coverageFiles, saveReport } from "./coverage-cache.mjs";
import { mergeReports, percentages } from "./coverage-lib.mjs";

const report = (assembly, coverSecondLine = false) => ({
  [`${assembly}.dll`]: {
    [`/checkout/src/shared/${assembly}/Code.cs`]: {
      Code: { Method: { Lines: { 1: 1, 2: Number(coverSecondLine) }, Branches: [] } },
    },
  },
});

test("reuses only reports whose test and transitive source inputs are unchanged", () => {
  const artifacts = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", ".artifacts");
  fs.mkdirSync(artifacts, { recursive: true });
  const parent = fs.mkdtempSync(path.join(artifacts, "coverage-cache-test-"));
  const root = path.join(parent, "checkout");
  const previousCache = process.env.TECK_COVERAGE_CACHE_DIR;
  process.env.TECK_COVERAGE_CACHE_DIR = path.join(parent, "cache");
  fs.mkdirSync(root);
  const put = (file, content) => {
    const target = path.join(root, file);
    fs.mkdirSync(path.dirname(target), { recursive: true });
    fs.writeFileSync(target, content);
  };
  try {
    execFileSync("git", ["init", "-q"], { cwd: root });
    put("Directory.Build.props", "<Project />");
    put("src/shared/Core/Core.csproj", "<Project />");
    const contracts = "contracts/commerce";
    put(
      "src/shared/Contracts/Contracts.csproj",
      `<Project><Protobuf Include="../../../${contracts}/grpc/v2/orders.proto" /></Project>`,
    );
    put(`${contracts}/grpc/v2/orders.proto`, "original");
    put(`${contracts}/http/v1/customer.openapi.yaml`, "original");
    put(`${contracts}/http/v1/edge-topology.json`, "original");
    put(`${contracts}/README.md`, "original");
    put("src/shared/Core/Code.cs", "original");
    put(
      "src/shared/Infra/Infra.csproj",
      '<Project><ProjectReference Include="../Core/Core.csproj" /><ProjectReference Include="../Contracts/Contracts.csproj" /></Project>',
    );
    put("src/shared/Infra/Code.cs", "original");
    put("src/shared/Persistence/Persistence.csproj", "<Project />");
    put("src/shared/Persistence/Code.cs", "original");
    put(
      "tests/unit/CoreTests/CoreTests.csproj",
      '<Project><ProjectReference Include="../../../src/shared/Core/Core.csproj" /><Content Include="../../assets/fixture.txt" /></Project>',
    );
    put("tests/unit/CoreTests/Test.cs", "original");
    put("tests/assets/fixture.txt", "original");
    put(
      "tests/unit/InfraTests/InfraTests.csproj",
      `<Project>
        <ProjectReference Include="../../../src/shared/Infra/Infra.csproj" />
        <Content Include="../../../${contracts}/http/v1/*.openapi.yaml" />
        <None Update="../../../${contracts}/http/v1/edge-topology.json" />
      </Project>`,
    );
    put("tests/unit/InfraTests/Test.cs", "original");
    put(
      "tests/integration/PersistenceTests/PersistenceTests.csproj",
      '<Project><ProjectReference Include="../../../src/shared/Persistence/Persistence.csproj" /></Project>',
    );
    put("tests/integration/PersistenceTests/Test.cs", "original");
    const assemblies = ["Core", "Infra", "Persistence"].map((name) => ({
      name,
      file: `src/shared/${name}/${name}.csproj`,
    }));
    const projects = [
      "tests/unit/CoreTests/CoreTests.csproj",
      "tests/unit/InfraTests/InfraTests.csproj",
      "tests/integration/PersistenceTests/PersistenceTests.csproj",
    ];
    const reports = [report("Core"), report("Infra"), report("Persistence")];
    const args = (index) => [
      root,
      projects[index],
      assemblies,
      projects,
      coverageFiles(root),
      "10.0.401",
    ];
    assert.equal(cachedReport(...args(0)), null);
    for (const [index, value] of reports.entries()) {
      saveReport(...args(index).slice(0, 2), value, ...args(index).slice(2));
      assert.deepEqual(cachedReport(...args(index)), value);
    }
    for (const invalid of [{}, report("Unknown"), { "Core.dll": {} }]) {
      assert.throws(() => saveReport(...args(0).slice(0, 2), invalid, ...args(0).slice(2)));
      assert.deepEqual(cachedReport(...args(0)), reports[0]);
    }
    for (const file of [
      "grpc/v2/orders.proto",
      "http/v1/customer.openapi.yaml",
      "http/v1/edge-topology.json",
    ]) {
      put(`${contracts}/${file}`, "changed");
      assert.equal(cachedReport(...args(1)), null, file);
      assert.deepEqual(cachedReport(...args(0)), reports[0]);
      assert.deepEqual(cachedReport(...args(2)), reports[2]);
      put(`${contracts}/${file}`, "original");
    }
    put(`${contracts}/README.md`, "changed");
    put(`${contracts}/examples/v1/example.json`, "not linked");
    put(`${contracts}/grpc/v2/unrelated.proto`, "not linked");
    assert.deepEqual(cachedReport(...args(1)), reports[1]);
    put(`${contracts}/http/v1/admin.openapi.yaml`, "new linked input");
    assert.equal(cachedReport(...args(1)), null);
    fs.unlinkSync(path.join(root, contracts, "http/v1/admin.openapi.yaml"));
    const secondRoot = path.join(parent, "second-checkout");
    const cache = process.env.TECK_COVERAGE_CACHE_DIR;
    for (const file of fs.readdirSync(cache)) {
      const location = path.join(cache, file);
      const entry = JSON.parse(fs.readFileSync(location, "utf8"));
      if (entry.project !== projects[0]) continue;
      entry.report = report("Core", true);
      fs.writeFileSync(location, JSON.stringify(entry));
      assert.equal(cachedReport(...args(0)), null);
      saveReport(...args(0).slice(0, 2), reports[0], ...args(0).slice(2));
    }
    fs.cpSync(root, secondRoot, { recursive: true });
    assert.deepEqual(cachedReport(secondRoot, ...args(2).slice(1)), reports[2]);
    assert.equal(
      cachedReport(
        ...args(0).slice(0, 2),
        [...assemblies, { name: "New", file: "src/shared/New/New.csproj" }],
        ...args(0).slice(3),
      ),
      null,
    );

    const previousCi = process.env.CI;
    try {
      process.env.CI = previousCi === "true" ? "false" : "true";
      assert.equal(cachedReport(...args(0)), null);
    } finally {
      if (previousCi === undefined) delete process.env.CI;
      else process.env.CI = previousCi;
    }

    const fixtureProjects = [
      "tests/integration/Commerce.IntegrationTests/Commerce.IntegrationTests.csproj",
      "tests/integration/Orders.IntegrationTests/Orders.IntegrationTests.csproj",
      "tests/integration/Licensing.IntegrationTests/Licensing.IntegrationTests.csproj",
      "tests/integration/CustomerGateway.IntegrationTests/CustomerGateway.IntegrationTests.csproj",
      "tests/integration/AdminGateway.IntegrationTests/AdminGateway.IntegrationTests.csproj",
      "tests/integration/SharedKernel.Infrastructure.IntegrationTests/SharedKernel.Infrastructure.IntegrationTests.csproj",
    ];
    const previousActions = process.env.GITHUB_ACTIONS;
    try {
      process.env.CI = "true";
      for (const project of fixtureProjects) {
        put(project, "<Project />");
        const fixtureArgs = [
          root,
          project,
          assemblies,
          [...projects, ...fixtureProjects],
          coverageFiles(root),
          "10.0.401",
        ];
        const save = () =>
          saveReport(...fixtureArgs.slice(0, 2), reports[0], ...fixtureArgs.slice(2));
        delete process.env.GITHUB_ACTIONS;
        save();
        assert.deepEqual(cachedReport(...fixtureArgs), reports[0]);
        process.env.GITHUB_ACTIONS = "true";
        assert.equal(cachedReport(...fixtureArgs), null);
        save();
        assert.deepEqual(cachedReport(...fixtureArgs), reports[0]);
        delete process.env.GITHUB_ACTIONS;
        assert.equal(cachedReport(...fixtureArgs), null);
      }
    } finally {
      if (previousCi === undefined) delete process.env.CI;
      else process.env.CI = previousCi;
      if (previousActions === undefined) delete process.env.GITHUB_ACTIONS;
      else process.env.GITHUB_ACTIONS = previousActions;
    }

    put("src/shared/Core/Code.cs", "changed");
    assert.equal(cachedReport(...args(0)), null);
    assert.equal(cachedReport(...args(1)), null);
    assert.deepEqual(cachedReport(...args(2)), reports[2]);
    const changedCore = report("Core", true);
    saveReport(...args(0).slice(0, 2), changedCore, ...args(0).slice(2));
    assert.deepEqual(cachedReport(...args(0)), changedCore);
    const complete = percentages(
      mergeReports([changedCore, reports[1], reports[2]]),
      assemblies.map(({ name }) => name),
    );
    const combined = percentages(
      mergeReports([changedCore, reports[1], cachedReport(...args(2))]),
      assemblies.map(({ name }) => name),
    );
    assert.deepEqual(combined, complete);
    assert.deepEqual(combined.Core, { line: 100, branch: 100 });

    put("src/shared/Core/Code.cs", "original");
    put("tests/assets/fixture.txt", "changed");
    assert.equal(cachedReport(...args(0)), null);
    assert.deepEqual(cachedReport(...args(1)), reports[1]);
    put("tests/assets/fixture.txt", "original");
    put("tests/unit/CoreTests/NewTest.cs", "new test");
    assert.equal(cachedReport(...args(0)), null);
    assert.deepEqual(cachedReport(...args(1)), reports[1]);
    put("Directory.Build.props", "<Project><PropertyGroup /></Project>");
    for (const [index] of projects.entries()) assert.equal(cachedReport(...args(index)), null);
  } finally {
    if (previousCache === undefined) delete process.env.TECK_COVERAGE_CACHE_DIR;
    else process.env.TECK_COVERAGE_CACHE_DIR = previousCache;
    fs.rmSync(parent, { recursive: true, force: true });
  }
});
