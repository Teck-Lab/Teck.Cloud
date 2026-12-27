import assert from "node:assert/strict";
import test from "node:test";
import kind from "../tests/e2e/kubernetes/Kind.E2ETests/project.json" with { type: "json" };
import { selectBackend, selectLanes, uncertainDeletion } from "./ci-scope.mjs";

const pr = { eventName: "pull_request" };
const push = { eventName: "push" };
const empty = { images: [], aspire: [], static: [] };

const targets = {
  images: ["keycloak-theme"],
  aspire: ["Identity.E2ETests"],
  static: ["SharedKernel.Infrastructure.IntegrationTests"],
};

test("one matrix entry per affected image, with Keycloak handled separately", () => {
  for (const options of [pr, push, { eventName: "merge_group" }]) {
    const images = ["Orders.Host", "keycloak-theme", "AdminGateway.Host"];
    const plan = selectLanes(["src/shared/Foo.cs"], { ...empty, images }, "main", options);
    assert.deepEqual(plan.image_projects, ["Orders.Host", "AdminGateway.Host"]);
    assert.equal(plan.images, true);
    assert.equal(plan.identity, true);
    const docs = selectLanes(["README.md"], empty, "main", options);
    assert.deepEqual(docs.image_projects, []);
    assert.equal(docs.images, false);
    const nested = selectLanes(
      ["src/services/orders/Orders.Host/AGENTS.md"],
      { ...targets, images },
      "main",
      options,
    );
    assert.equal(nested.docsOnly, true);
    assert.equal(nested.identity || nested.images || nested.aspire, false);
    assert.equal(plan.docsOnly, false);
  }
  assert.throws(() => selectLanes([], { ...empty, images: ["--all"] }, "main", pr));
});

test("queued candidates run the main lanes without a PR base ref", () => {
  const files = [".github/workflows/ci.yml"];
  const queued = selectLanes(files, targets, "", { eventName: "merge_group" });
  assert.deepEqual(queued, selectLanes(files, targets, "main", pr));
  assert.equal(queued.backend, true);
  assert.deepEqual(queued.modes, ["full", "sandbox"]);
});

test("transitive theme inputs select the deployed image and browser without backend tests", () => {
  for (const file of [
    "src/packages/ui/button.tsx",
    "src/packages/styles/theme.css",
    "src/packages/design-tokens/palette.json",
  ]) {
    const plan = selectLanes([file], targets, "main", pr);
    assert.equal(plan.aspire, true);
    assert.equal(plan.web, true);
    assert.equal(plan.identity, true);
    assert.equal(plan.images, false);
    assert.equal(plan.backend, false);
    assert.equal(plan.static, false);
    assert.deepEqual(plan.modes, ["full"]);
  }
});

test("mixed edits and unknown inputs keep backend checks, including a baseline-only edit", () => {
  for (const file of [
    "src/shared/Orders.cs",
    "tools/coverage-baseline.json",
    "Directory.Build.props",
  ]) {
    const plan = selectLanes(["src/packages/ui/button.tsx", file], targets, "main", pr);
    assert.equal(plan.backend, true);
    assert.equal(plan.static, true);
    assert.equal(plan.aspire, true);
    assert.deepEqual(plan.modes, ["full"]);
  }
});

test("only same-target integration PRs suppress KIND, not other affected lanes", () => {
  for (const file of [
    "deployment/base/identity/service.yaml",
    "tests/fixtures/Identity.TestHost/packages.lock.json",
    "tools/ci-scope.mjs",
  ]) {
    const child = selectLanes([file], targets, "integration/example", pr);
    assert.deepEqual(child.modes, []);
    assert.equal(child.kubernetes, false);
    assert.equal(child.aspire, true);
    assert.equal(child.backend, !file.startsWith("deployment/"));
  }
  for (const base of ["main", "", "unexpected"]) {
    assert.deepEqual(
      selectLanes(["deployment/base/identity/service.yaml"], empty, base, pr).modes,
      ["full"],
    );
  }
});

test("prose never selects KIND; machine contracts reach backend and only deployed consumers", () => {
  for (const file of [
    "docs/testing/strategy.md",
    "docs/other.json",
    "contracts/commerce/http/v1/edge-and-service-http.md",
    "deployment/README.md",
  ]) {
    const plan = selectLanes([file], empty, "main", pr);
    assert.equal(
      plan.identity || plan.images || plan.aspire || plan.backend || plan.static || plan.kubernetes,
      false,
    );
    assert.deepEqual(selectLanes([file], targets, "main", pr).modes, []);
  }
  for (const file of [
    "contracts/commerce/grpc/v2/orders.proto",
    "contracts/commerce/http/v1/edge-topology.json",
    "contracts/commerce/http/v1/admin.openapi.yaml",
    "contracts/dedicated-postgresql/events/v1/signalr-events.schema.json",
  ]) {
    const files = [file];
    const plan = selectLanes(files, { ...targets, images: ["Orders"] }, "main", pr);
    assert.equal(plan.backend && plan.static && plan.aspire, true);
    assert.deepEqual(plan.modes, []);
    assert.deepEqual(
      selectLanes(files, { ...empty, images: ["Identity.TestHost"] }, "", push).modes,
      ["full"],
    );
  }
});

test("explicit deployment, build, lock and linked inputs work without Nx edges", () => {
  for (const file of [
    "deployment/local/identity/kustomization.yaml",
    "tests/fixtures/Identity.TestHost/packages.lock.json",
    "tests/fixtures/Identity.ClusterProbe/Dockerfile",
    "tests/e2e/web/Identity.E2ETests/IdentityProvisioner.cs",
    "src/aspire/Teck.Cloud.AppHost/Identity/runtime.json",
    "src/aspire/Teck.Cloud.AppHost/KindCommonPlatform.cs",
    "tests/e2e/kubernetes/Kind.E2ETests/Manifests/smoke.yaml",
    "Directory.Build.props",
    "bun.lock",
    ".dockerignore",
    "nx.json",
  ]) {
    for (const event of [pr, push]) {
      assert.deepEqual(selectLanes([file], empty, "main", event).modes, ["full"], file);
    }
  }
});

test("only exact deployed image intersections count, not unrelated apps or Aspire projects", () => {
  const { projects } = kind.targets["test:kubernetes"].dependsOn.find(
    (dependency) => dependency.target === "container:build",
  );
  for (const image of [...projects, "Identity.TestHost2", "Orders"]) {
    const plan = selectLanes(
      ["src/shared/library/Input.cs"],
      { ...empty, images: [image] },
      "main",
      pr,
    );
    assert.equal(plan.kubernetes, projects.includes(image));
  }
  assert.deepEqual(
    selectLanes(["src/aspire/Other.AppHost/Program.cs"], empty, "main", pr).modes,
    [],
  );
});

test("mode-sensitive edits exercise both on PR and push, including either side of a rename", () => {
  for (const file of [
    "src/aspire/Teck.Cloud.AppHost/KindHostingExtensions.cs",
    "src/aspire/Teck.Cloud.AppHost/KindIdentityHostingExtensions.cs",
    "src/aspire/Teck.Cloud.AppHost/StartupPreflight.cs",
    "tests/e2e/kubernetes/Kind.E2ETests/ClusterTests.cs",
    "tests/e2e/kubernetes/Kind.E2ETests/SandboxTests.cs",
    "deployment/local/identity/ambient.yaml",
    "deployment/sandbox/resource.yaml",
    "tools/ci-scope.mjs",
    ".github/workflows/ci.yml",
  ]) {
    assert.deepEqual(
      selectLanes([file, "outside/new"], empty, "main", pr).modes,
      ["full", "sandbox"],
      file,
    );
    assert.deepEqual(
      selectLanes(["outside/old", file], empty, "", push).modes,
      ["full", "sandbox"],
      file,
    );
  }
});

test("a lost build input falls back to full unless the project is demonstrably unrelated", () => {
  const project = "src/services/orders/Orders/Orders.csproj";
  const old = "src/services/orders/Orders/Old.cs";
  const removed = "shared/runtime.json";
  const before = [project, old, removed];
  assert.equal(uncertainDeletion([old], before, [project]), false);
  assert.equal(uncertainDeletion([project, old], before, []), true);
  const uncertainPlatformImpact = uncertainDeletion([removed, "new.json"], before, [
    project,
    old,
    "new.json",
  ]);
  assert.deepEqual(
    selectLanes([removed], empty, "main", { ...pr, uncertainPlatformImpact }).modes,
    ["full"],
  );
  assert.equal(uncertainDeletion([removed], before, before), false);
});

test("dispatch affects KIND only and cannot override required PR or push modes", () => {
  const eventName = "workflow_dispatch";
  for (const [manualKindMode, modes] of [
    ["full", ["full"]],
    ["sandbox", ["sandbox"]],
    ["both", ["full", "sandbox"]],
  ]) {
    const plan = selectLanes([], empty, "", { eventName, manualKindMode });
    assert.deepEqual(plan.modes, modes);
    assert.equal(plan.kubernetes && plan.identity, true);
    assert.equal(plan.backend || plan.aspire || plan.images, false);
  }
  for (const manualKindMode of [undefined, "", "auto", "constructor"]) {
    assert.throws(() => selectLanes([], empty, "", { eventName, manualKindMode }));
  }
  for (const event of [pr, push]) {
    assert.throws(() =>
      selectLanes([], empty, "integration/x", { ...event, manualKindMode: "sandbox" }),
    );
  }
});

test("service images and backend tests run independently even with no affected theme", () => {
  const plan = selectLanes(
    ["src/services/orders/Order.cs"],
    { ...targets, images: ["Orders"] },
    "main",
    pr,
  );
  assert.equal(plan.identity, true);
  assert.equal(plan.images, true);
  assert.equal(plan.backend, true);
  assert.equal(plan.kubernetes, false);
});

test("preview scripts, tooling tests and prose do not start backend or identity jobs", () => {
  for (const eventName of ["pull_request", "merge_group", "push"]) {
    for (const file of [
      "tools/steel-preview.mjs",
      "tools/steel-viewer.mjs",
      "tools/aspire-preview.test.mjs",
      "tools/steel-viewer.test.mjs",
      "tools/example.test.mjs",
    ]) {
      const plan = selectLanes([file, "docs/guide.md"], empty, "main", { eventName });
      assert.equal(plan.toolingOnly, true);
      assert.equal(plan.docsOnly, false);
      assert.equal(plan.backend || plan.identity || plan.kubernetes, false);
    }
  }
  for (const file of [
    "tools/build-service-image.mjs",
    "tools/foo.mjs",
    "tools/steel-preview-other.mjs",
    "src/shared/Thing.cs",
    "nx.json",
    "tools/ci-scope.mjs",
  ]) {
    const plan = selectLanes(["tools/steel-preview.mjs", file], empty, "main", pr);
    assert.equal(plan.toolingOnly, false);
    assert.equal(plan.backend, true);
  }
});

const unit = "tests/unit/Core/Core.csproj";
const orders = "tests/integration/Orders/Orders.csproj";
const commerce = "tests/integration/Commerce/Commerce.csproj";
const inventory = { unit: [unit], integration: [orders, commerce] };
const source = "src/services/orders/Host/App.cs";
const project = (root, target) => ({ data: { root, targets: { [target]: {} } } });
const nodes = {
  Host: project("src/services/orders/Host", "build"),
  Core: project("tests/unit/Core", "test"),
  Orders: project("tests/integration/Orders", "test:integration"),
  "custom-commerce": project("tests/integration/Commerce", "test:integration"),
};
function subset(files, affected, graph = nodes, head = files) {
  return selectBackend(files, inventory, graph, new Set(affected), new Set(head));
}
test("affected projects map by root even when the Nx name differs from the csproj", () => {
  assert.deepEqual(subset([source], ["Host", "custom-commerce"]), {
    unit: [],
    integration: [commerce],
  });
  assert.deepEqual(subset([source, "docs/guide.md"], ["Host", "Core", "Orders"]), {
    unit: [unit],
    integration: [orders],
  });
  assert.deepEqual(subset(["tests/unit/Core/A.cs"], ["Core"]), { unit: [unit], integration: [] });
  assert.deepEqual(subset(["tests/integration/Orders/T.cs"], ["Orders"]), {
    unit: [],
    integration: [orders],
  });
});
test("shared, deleted, unmapped and ambiguous inputs preserve complete test coverage", () => {
  for (const file of [
    "src/shared/SharedKernel.Core/Core.cs",
    "Directory.Build.props",
    "src/services/orders/Host/Host.csproj",
    "tools/ci-scope.mjs",
    "contracts/x.proto",
    "src/services/Unmapped/File.cs",
    "tests/fixtures/Fixture.cs",
  ]) {
    assert.deepEqual(subset([source, file], ["Host", "Orders"]), inventory, file);
  }
  assert.deepEqual(subset([source], ["Host", "Orders"], nodes, []), inventory);
  assert.deepEqual(subset([source], ["Orders"]), inventory);
  assert.deepEqual(subset([source], ["Host"]), inventory);
  assert.deepEqual(
    subset([source], ["Host", "Orders"], { ...nodes, Core: project("tests/unit/Core", "wrong") }),
    inventory,
  );
  assert.deepEqual(
    subset([source], ["Host", "Orders"], { ...nodes, duplicate: nodes.Core }),
    inventory,
  );
});

test("a real project hit or uncertain deletion takes priority over a tooling shortcut", () => {
  const files = ["tools/steel-preview.mjs"];
  assert.equal(selectLanes(files, { ...empty, affectedProject: true }, "main", pr).backend, true);
  assert.equal(
    selectLanes(files, empty, "main", { ...pr, uncertainPlatformImpact: true }).backend,
    true,
  );
});
