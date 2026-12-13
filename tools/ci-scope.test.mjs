import assert from "node:assert/strict";
import test from "node:test";
import { selectLanes } from "./ci-scope.mjs";

const targets = {
  images: ["keycloak-theme"],
  aspire: ["Identity.E2ETests"],
  kubernetes: ["Kind.E2ETests"],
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
    assert.equal(plan.images, true);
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
    ".github/workflows/ci.yml",
  ]) {
    const plan = selectLanes(["src/packages/ui/button.tsx", file], targets, "main");
    assert.equal(plan.coverage, true);
    assert.equal(plan.incremental, false);
    assert.equal(plan.static, true);
    assert.deepEqual(plan.modes, ["full", "sandbox"]);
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
    assert.deepEqual(selectLanes(files, targets, target).modes, ["full", "sandbox"]);
  }
});

test("docs do not request runners and a deployment overlay triggers KIND even without an Nx edge", () => {
  const empty = { images: [], aspire: [], static: [], kubernetes: [] };
  const plan = selectLanes(["docs/testing.md"], empty, "main");
  assert.equal(
    plan.images || plan.aspire || plan.coverage || plan.static || plan.kubernetes,
    false,
  );
  assert.deepEqual(
    selectLanes(["deployment/local/identity/kustomization.yaml"], empty, "main").modes,
    ["full", "sandbox"],
  );
});
