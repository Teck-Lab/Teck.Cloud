import { execFileSync, spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";

// A new child ref has no destination tip. Only narrow the check when one
// fetched integration tip is in this child's history and still outside main.
function childBase(head, cwd) {
  const tips = execFileSync(
    "git",
    [
      "for-each-ref",
      "--format=%(objectname)",
      "--count=2",
      `--merged=${head}`,
      "--no-merged=refs/remotes/origin/main",
      "refs/remotes/origin/integration/",
    ],
    { cwd, encoding: "utf8" },
  ).trim();
  return tips && !tips.includes("\n") ? tips : "origin/main";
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
