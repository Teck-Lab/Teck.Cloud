import { execFileSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

// Squash merges change the commit ID even when the tested files are identical.
export const coverageArtifact = (number, tree) => `verification-coverage-pr-${number}-${tree}`;

export function mergedRun(repo, sha, tree, pulls, runsForHead) {
  const matches = pulls.filter(
    (pr) =>
      pr.merged_at &&
      pr.merge_commit_sha === sha &&
      pr.base.ref === "main" &&
      pr.head.repo?.full_name === repo,
  );
  if (matches.length !== 1) return null;
  const [pr] = matches;
  const run = runsForHead(pr.head.sha).find(
    (candidate) =>
      candidate.event === "pull_request" &&
      candidate.conclusion === "success" &&
      candidate.head_sha === pr.head.sha &&
      candidate.head_repository?.full_name === repo,
  );
  return run ? { id: run.id, name: coverageArtifact(pr.number, tree) } : null;
}

export function importReports(dir, output) {
  fs.mkdirSync(path.dirname(output), { recursive: true });
  fs.mkdirSync(output);
  for (const project of fs.readdirSync(dir, { withFileTypes: true })) {
    if (!project.isDirectory()) continue;
    const source = path.join(dir, project.name);
    const reports = fs
      .readdirSync(source, { withFileTypes: true })
      .filter((file) => file.isFile() && /^coverage\..+\.json$/.test(file.name));
    if (reports.length !== 1) throw Error("Expected one raw coverage report per project");
    const target = path.join(output, project.name);
    fs.mkdirSync(target);
    fs.copyFileSync(path.join(source, reports[0].name), path.join(target, "coverage.pr.json"));
  }
}

function download(repo, sha, tree) {
  const gh = (...args) =>
    execFileSync("gh", args, {
      encoding: "utf8",
      timeout: 30000,
      stdio: ["ignore", "pipe", "pipe"],
    });
  const api = (resource) => JSON.parse(gh("api", `repos/${repo}/${resource}`));
  const run = mergedRun(
    repo,
    sha,
    tree,
    api(`commits/${sha}/pulls`),
    (head) =>
      api(`actions/workflows/ci.yml/runs?event=pull_request&head_sha=${head}`).workflow_runs,
  );
  if (!run) return false;

  // Only copy raw per-project reports. Never trust the uploaded summary or execute PR files.
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), "pr-coverage-"));
  try {
    gh("run", "download", String(run.id), "--repo", repo, "--name", run.name, "--dir", dir);
    importReports(dir, ".artifacts/coverage");
    console.log(`Checking ${run.name} from CI run ${run.id}`);
    return true;
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const { GITHUB_EVENT_NAME, GITHUB_BASE_REF, GITHUB_SHA, GITHUB_REPOSITORY, GITHUB_OUTPUT } =
    process.env;
  const tree = execFileSync("git", ["rev-parse", "HEAD^{tree}"], { encoding: "utf8" }).trim();
  if (GITHUB_EVENT_NAME === "pull_request" && GITHUB_BASE_REF === "main") {
    const { number } = JSON.parse(fs.readFileSync(process.env.GITHUB_EVENT_PATH, "utf8"));
    fs.appendFileSync(GITHUB_OUTPUT, `name=${coverageArtifact(number, tree)}\n`);
  } else if (GITHUB_EVENT_NAME === "push") {
    try {
      if (!download(GITHUB_REPOSITORY, GITHUB_SHA, tree)) process.exitCode = 1;
    } catch (error) {
      console.warn("Could not retrieve matching PR coverage:", error.code ?? error.status);
      process.exitCode = 1;
    }
  }
}
