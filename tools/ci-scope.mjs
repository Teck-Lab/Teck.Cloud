import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { projectsUnder } from "./backend-tests.mjs";
import { documentationOnly, toolingOnly } from "./documentation-only.mjs";

const documentation = /^(?:docs\/|openspec\/|\.github\/(?!workflows\/ci\.yml$))|\.mdx?$/;
const contract = /^contracts\/.*\.(?:proto|json|yaml)$/;
const nonDoc = (file) => !documentation.test(file);
const web =
  /^src\/(?:apps\/keycloak-theme\/(?:src\/|public\/|tailwind\.)|packages\/(?:ui|styles|design-tokens)\/)/;
const deployed = new Set(["keycloak-theme", "Identity.TestHost", "Identity.ClusterProbe"]);
const platform =
  /^(?:deployment\/|tests\/e2e\/kubernetes\/|src\/aspire\/Teck\.Cloud\.AppHost\/|src\/apps\/keycloak-theme\/|tests\/fixtures\/Identity\.(?:TestHost|ClusterProbe)\/|tests\/e2e\/web\/Identity\.E2ETests\/IdentityProvisioner\.cs$)/;
const sharedBuild =
  /^(?:\.dockerignore|\.editorconfig|\.node-version|\.nxignore|Directory\.(?:Build|Packages|Solution)\.(?:props|targets)|Teck\.Cloud\.slnx|bun\.lock|(?:global|nx|package|stylecop|tsconfig(?:\.base)?)\.json|nuget\.config)$/;
const modeSelection =
  /^(?:tools\/ci-scope\.mjs|\.github\/workflows\/ci\.yml|deployment\/local\/identity\/ambient\.yaml|src\/aspire\/Teck\.Cloud\.AppHost\/(?:KindHostingExtensions|KindIdentityHostingExtensions|StartupPreflight)\.cs|tests\/e2e\/kubernetes\/Kind\.E2ETests\/(?:(?:ClusterTests|KindProtectedPathProof|IdentityDeploymentProof|PlatformProof)\.cs|ProtectedPathManifests\/ambient\.yaml))$/;

// A removed project can disappear from the head graph. Only exempt ordinary application
// files whose owning project survives, not shared, linked or unowned build inputs.
export function uncertainDeletion(files, before, after) {
  const current = new Set(after);
  const stableApps = before
    .filter(
      (file) =>
        /^src\/(?:apps|services)\/.*\/(?:[^/]+\.csproj|package\.json|project\.json)$/.test(file) &&
        current.has(file),
    )
    .map((file) => `${path.posix.dirname(file)}/`);
  const previous = new Set(before);
  return files.some(
    (file) =>
      previous.has(file) &&
      !current.has(file) &&
      nonDoc(file) &&
      !contract.test(file) &&
      !stableApps.some((root) => file.startsWith(root)),
  );
}

function kindModes(changed, images, child, eventName, manualKindMode, uncertainPlatformImpact) {
  if (eventName === "workflow_dispatch") {
    assert(["sandbox", "full", "both"].includes(manualKindMode), "Invalid or missing kind_mode");
    return manualKindMode === "both" ? ["full", "sandbox"] : [manualKindMode];
  }
  assert(manualKindMode === undefined || manualKindMode === "", "kind_mode requires dispatch");
  assert(["pull_request", "merge_group", "push"].includes(eventName), "Unknown CI event");
  if (child || !changed.length) return [];
  if (
    changed.some(
      (file) => modeSelection.test(file) || (platform.test(file) && /sandbox/i.test(file)),
    )
  )
    return ["full", "sandbox"];
  return uncertainPlatformImpact ||
    images.some((name) => deployed.has(name)) ||
    changed.some((file) => platform.test(file) || sharedBuild.test(file))
    ? ["full"]
    : [];
}

/** @param {{eventName: string, manualKindMode?: string, uncertainPlatformImpact?: boolean}} options */
export function selectLanes(
  files,
  targets,
  baseRef,
  { eventName, manualKindMode, uncertainPlatformImpact = false },
) {
  const child = eventName === "pull_request" && baseRef.startsWith("integration/");
  const docsOnly = eventName !== "workflow_dispatch" && documentationOnly(files);
  const changed = docsOnly ? [] : files.filter(nonDoc);
  const tooling =
    eventName !== "workflow_dispatch" &&
    !uncertainPlatformImpact &&
    toolingOnly(files) &&
    !targets.affectedProject &&
    !targets.images.length &&
    !targets.aspire.length &&
    !targets.static.length;
  const backend =
    !tooling && changed.some((file) => !web.test(file) && !file.startsWith("deployment/"));
  const modes = kindModes(
    changed,
    targets.images,
    child,
    eventName,
    manualKindMode,
    uncertainPlatformImpact,
  );
  const kubernetes = modes.length > 0;
  const aspire = !docsOnly && targets.aspire.length > 0;
  const staticHandlers = backend && targets.static.length > 0;
  const theme = !docsOnly && targets.images.includes("keycloak-theme");
  const imageProjects = docsOnly ? [] : targets.images.filter((name) => name !== "keycloak-theme");
  for (const project of imageProjects) assert.match(project, /^[A-Za-z0-9][\w.-]*$/);
  return {
    child,
    docsOnly,
    toolingOnly: tooling,
    web:
      changed.length > 0 &&
      changed.every((file) => web.test(file)) &&
      targets.aspire.includes("Identity.E2ETests"),
    backend,
    static: staticHandlers,
    aspire,
    kubernetes,
    modes,
    theme,
    identity: backend || aspire || kubernetes || theme,
    images: imageProjects.length > 0,
    image_projects: imageProjects,
  };
}

// Match roots, not project names. Commerce.IntegrationTests has a custom Nx name.
// Only narrow ordinary source edits when both the owner and test graph are known.
export function selectBackend(files, inventory, nodes, affected, head) {
  const changes = files.filter((file) => !documentationOnly([file]));
  const roots = new Map();
  for (const [name, { data }] of Object.entries(nodes)) {
    if (roots.has(data.root)) return inventory;
    roots.set(data.root, name);
  }
  if (!changes.length) return inventory;
  const selected = { unit: [], integration: [] };
  for (const lane of ["unit", "integration"]) {
    const target = lane === "unit" ? "test" : "test:integration";
    for (const file of inventory[lane]) {
      const owner = roots.get(path.posix.dirname(file));
      if (!owner || !nodes[owner].data.targets?.[target]) return inventory;
      if (affected.has(owner)) selected[lane].push(file);
    }
  }
  for (const file of changes) {
    if (!head.has(file) || !/^(?:src\/services|tests\/(?:unit|integration))\/.+\.cs$/.test(file))
      return inventory;
    let dir = path.posix.dirname(file);
    while (dir !== "." && !roots.has(dir)) dir = path.posix.dirname(dir);
    if (dir === "." || !affected.has(roots.get(dir))) return inventory;
  }
  return selected.unit.length || selected.integration.length ? selected : inventory;
}

function nx(...args) {
  return JSON.parse(
    execFileSync("bun", ["run", "nx", ...args], { encoding: "utf8", maxBuffer: 32 * 1024 * 1024 }),
  );
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const { NX_BASE, NX_HEAD, GITHUB_EVENT_NAME, GITHUB_BASE_REF, TECK_CI_KIND_MODE } = process.env;
  const paths = (...args) =>
    execFileSync("git", args, { encoding: "utf8", maxBuffer: 16 * 1024 * 1024 })
      .split("\0")
      .filter(Boolean);
  const files = paths("diff", "--no-renames", "--name-only", "-z", NX_BASE, NX_HEAD);
  const snapshot = (ref) => paths("ls-tree", "-r", "--name-only", "-z", ref);
  const before = snapshot(NX_BASE);
  const after = snapshot(NX_HEAD);
  const {
    graph: { nodes },
  } = nx("graph", "--print");
  const names = nx("show", "projects", "--affected", "--json");
  assert(
    Array.isArray(names) &&
      names.every((name) => typeof name === "string" && Object.hasOwn(nodes, name)),
    "Invalid Nx project list",
  );
  const affected = new Set(names);
  const withTarget = (target) => names.filter((name) => nodes[name].data.targets?.[target]);
  const plan = selectLanes(
    files,
    {
      affectedProject: names.some((name) => nodes[name].data.root !== "."),
      images: withTarget("container:build"),
      aspire: withTarget("test:e2e"),
      static: withTarget("verify:static"),
    },
    GITHUB_BASE_REF ?? "",
    {
      eventName: GITHUB_EVENT_NAME,
      manualKindMode: TECK_CI_KIND_MODE,
      uncertainPlatformImpact: uncertainDeletion(files, before, after),
    },
  );
  const inventory = {
    unit: await projectsUnder("tests/unit"),
    integration: await projectsUnder("tests/integration"),
  };
  const suites = plan.backend
    ? selectBackend(files, inventory, nodes, affected, new Set(after))
    : { unit: [], integration: [] };
  plan.unit_projects = suites.unit;
  plan.integration_projects = suites.integration;
  plan.unit = suites.unit.length > 0;
  plan.backend = suites.integration.length > 0;
  plan.identity = plan.backend || plan.static || plan.aspire || plan.kubernetes || plan.theme;
  console.table(plan);
  fs.appendFileSync(
    process.env.GITHUB_OUTPUT,
    Object.entries(plan)
      .map(([name, value]) => `${name}=${JSON.stringify(value)}\n`)
      .join(""),
  );
}
