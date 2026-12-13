import assert from "node:assert/strict";
import test from "node:test";
import { selectLanes } from "./ci-scope.mjs";

const targets = {
  images: ["keycloak-theme"],
  aspire: ["Identity.E2ETests"],
  static: ["SharedKernel.Infrastructure.IntegrationTests"],
};

test("theme changes still exercise browser login without provisioning clusters or running .NET coverage", () => {
  for (const file of [
    "src/packages/ui/button.tsx",
    "src/packages/styles/theme.css",
    "src/packages/design-tokens/palette.json",
  ]) {
    const plan = selectLanes([file], targets, "main");
    assert.equal(plan.aspire, true);
    assert.equal(plan.web, true);
    assert.equal(plan.identity, true);
    assert.equal(plan.images, false);
    assert.equal(plan.coverage, false);
    assert.equal(plan.static, false);
    assert.deepEqual(plan.modes, []);
  }
});

test("mixed edits and unknown inputs keep backend checks, including a baseline-only edit", () => {
  for (const file of [
    "src/shared/Orders.cs",
    "tools/coverage-baseline.json",
    "Directory.Build.props",
  ]) {
    const plan = selectLanes(["src/packages/ui/button.tsx", file], targets, "main");
    assert.equal(plan.coverage, true);
    assert.equal(plan.incremental, false);
    assert.equal(plan.static, true);
    assert.equal(plan.aspire, true);
    assert.deepEqual(plan.modes, []);
  }
});

test("child PRs use incremental coverage and sandbox KIND only for relevant platform changes", () => {
  const child = "integration/teccl-35";
  const ordinary = selectLanes(["src/services/orders/Order.cs"], targets, child);
  assert.equal(ordinary.incremental, true);
  assert.deepEqual(ordinary.modes, []);
  const files = ["deployment/base/identity/service.yaml"];
  assert.deepEqual(selectLanes(files, targets, child).modes, ["sandbox"]);
  for (const target of ["main", "", "unexpected"]) {
    assert.deepEqual(selectLanes(files, targets, target).modes, ["full"]);
  }
});

test("docs do not request runners and a deployment overlay triggers KIND even without an Nx edge", () => {
  const empty = { images: [], aspire: [], static: [] };
  const plan = selectLanes(["docs/testing.md"], empty, "main");
  assert.equal(
    plan.identity || plan.images || plan.aspire || plan.coverage || plan.static || plan.kubernetes,
    false,
  );
  assert.deepEqual(
    selectLanes(["deployment/local/identity/kustomization.yaml"], empty, "main").modes,
    ["full"],
  );
});

test("changes to KIND mode handling exercise both configurations on main", () => {
  for (const file of [
    "src/aspire/Teck.Cloud.AppHost/KindHostingExtensions.cs",
    "tests/e2e/kubernetes/Kind.E2ETests/ClusterTests.cs",
  ]) {
    assert.deepEqual(selectLanes([file], targets, "main").modes, ["full", "sandbox"]);
    assert.deepEqual(selectLanes([file], targets, "integration/example").modes, ["sandbox"]);
  }
});

test("service images and coverage run independently even with no affected theme", () => {
  const plan = selectLanes(
    ["src/services/orders/Order.cs"],
    { ...targets, images: ["Orders"] },
    "main",
  );
  assert.equal(plan.identity, true);
  assert.equal(plan.images, true);
  assert.equal(plan.coverage, true);
  assert.equal(plan.kubernetes, false);
});
