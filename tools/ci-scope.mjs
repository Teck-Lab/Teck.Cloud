import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const documentation = /^(?:docs\/|openspec\/|\.github\/(?!workflows\/ci\.yml$))|\.mdx?$/;
const web =
  /^src\/(?:apps\/keycloak-theme\/(?:src\/|public\/|tailwind\.)|packages\/(?:ui|styles|design-tokens)\/)/;
const platform =
  /^(?:deployment\/|src\/aspire\/|src\/apps\/keycloak-theme\/image\/|tests\/(?:e2e\/kubernetes|fixtures\/Identity\.)|\.github\/workflows\/ci\.yml$|nx\.json$)/;

export function selectLanes(files, targets, baseRef) {
  const child = baseRef.startsWith("integration/");
  const changed = files.filter((file) => !documentation.test(file));
  const backend = changed.some((file) => !web.test(file) && !file.startsWith("deployment/"));
  const infrastructure = changed.some((file) => platform.test(file));
  const kubernetes = infrastructure || (!child && backend && targets.kubernetes.length > 0);
  const aspire = targets.aspire.length > 0;
  const staticHandlers = backend && targets.static.length > 0;
  return {
    child,
    incremental: child && backend,
    web:
      changed.length > 0 &&
      changed.every((file) => web.test(file)) &&
      targets.aspire.includes("Identity.E2ETests"),
    coverage: backend,
    static: staticHandlers,
    aspire,
    kubernetes,
    modes: kubernetes ? (child ? ["sandbox"] : ["full", "sandbox"]) : [],
    images: backend || aspire || kubernetes || targets.images.length > 0,
  };
}

if (path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const files = execFileSync(
    "git",
    ["diff", "--no-renames", "--name-only", "-z", process.env.NX_BASE, process.env.NX_HEAD],
    { encoding: "utf8" },
  )
    .split("\0")
    .filter(Boolean);
  const affected = (target) =>
    JSON.parse(
      execFileSync(
        "bun",
        ["run", "nx", "show", "projects", "--affected", `--with-target=${target}`, "--json"],
        { encoding: "utf8" },
      ),
    );
  const plan = selectLanes(
    files,
    {
      images: affected("container:build"),
      aspire: affected("test:e2e"),
      kubernetes: affected("test:kubernetes"),
      static: affected("verify:static"),
    },
    process.env.GITHUB_BASE_REF ?? "",
  );
  console.table(plan);
  fs.appendFileSync(
    process.env.GITHUB_OUTPUT,
    Object.entries(plan)
      .map(([name, value]) => `${name}=${JSON.stringify(value)}\n`)
      .join(""),
  );
}
