import { execFileSync, spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";

// Managed checkouts may fetch only the child and its integration branch.
// Exclude landed integration tips whenever the main ref is available.
function childBase(head, cwd) {
  const main = "refs/remotes/origin/main";
  const probe = spawnSync("git", ["show-ref", "--verify", "--quiet", main], { cwd });
  if (probe.error) throw probe.error;
  if (probe.status !== 0 && probe.status !== 1) throw new Error("Cannot check origin/main.");
  const hasMain = probe.status === 0;
  const tips = execFileSync(
    "git",
    [
      "for-each-ref",
      "--format=%(objectname)",
      "--count=2",
      `--merged=${head}`,
      ...(hasMain ? [`--no-merged=${main}`] : []),
      "refs/remotes/origin/integration/",
    ],
    { cwd, encoding: "utf8" },
  ).trim();
  if (tips && !tips.includes("\n")) return tips;
  if (hasMain) return "origin/main";
  throw new Error("No unique integration base. Fetch origin/main or set NX_BASE.");
}

// Git supplies the actual destination tip even for HEAD:refs/heads/agent/...,
// which need not have an upstream tracking branch.
export function pushBase(input, head, firstPushBase, cwd) {
  const bases = new Set();
  for (const line of input.split(/\r?\n/u)) {
    if (!line) continue;
    const [, local, ref, remote] = line.split(" ");
    if (!ref.startsWith("refs/heads/") || /^0+$/u.test(local)) continue;
    if (local !== head) throw new Error("Check out the branch being pushed so Nx tests its HEAD.");
    if (!/^0+$/u.test(remote)) bases.add(remote);
    else if (firstPushBase) bases.add(firstPushBase);
    else if (ref.startsWith("refs/heads/agent/")) bases.add(childBase(head, cwd));
    else bases.add("origin/main");
  }
  if (bases.size > 1) throw new Error("Push branches with different base commits separately.");
  return bases.values().next().value;
}

if (import.meta.main) {
  const input = readFileSync(0, "utf8");
  const head = execFileSync("git", ["rev-parse", "HEAD"], { encoding: "utf8" }).trim();
  const base = pushBase(input, head, process.env.NX_BASE);
  if (base) {
    const result = spawnSync(
      "bun",
      [
        "run",
        "nx",
        "affected",
        "--targets=typecheck,build,test",
        "--exclude=tests/architecture/**,tests/integration/**,tests/e2e/**",
        "--parallel=2",
        "--output-style=static",
        `--base=${base}`,
        `--head=${head}`,
      ],
      { stdio: ["ignore", "inherit", "inherit"] },
    );
    if (result.error) throw result.error;
    process.exitCode = result.status ?? 1;
  }
}
