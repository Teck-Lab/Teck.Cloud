import { execFileSync, spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";

// Git supplies the actual destination tip even for HEAD:refs/heads/agent/...,
// which need not have an upstream tracking branch.
export function pushBase(input, head, firstPushBase) {
  const bases = new Set();
  for (const line of input.split(/\r?\n/u)) {
    if (!line) continue;
    const [, local, ref, remote] = line.split(" ");
    if (!ref.startsWith("refs/heads/") || /^0+$/u.test(local)) continue;
    if (local !== head) throw new Error("Check out the branch being pushed so Nx tests its HEAD.");
    bases.add(/^0+$/u.test(remote) ? firstPushBase : remote);
  }
  if (bases.size > 1) throw new Error("Push branches with different base commits separately.");
  return bases.values().next().value;
}

if (import.meta.main) {
  const input = readFileSync(0, "utf8");
  const head = execFileSync("git", ["rev-parse", "HEAD"], { encoding: "utf8" }).trim();
  const base = pushBase(input, head, process.env.NX_BASE || "origin/main");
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
