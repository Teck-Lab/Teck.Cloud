import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { cachedReport, coverageFiles, saveReport, validateReport } from "./coverage-cache.mjs";
import { mergeReports, percentages, verifyBaseline } from "./coverage-lib.mjs";
import { dotnet, prepareCoverage, rerun } from "./coverage-process.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
process.chdir(root);
const output = path.join(root, ".artifacts", "coverage");
const baselinePath = "tools/coverage-baseline.json";
function files(directory, suffix) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    if (["bin", "obj"].includes(entry.name)) return [];
    const full = path.join(directory, entry.name);
    if (entry.isDirectory()) return files(full, suffix);
    if (!full.endsWith(suffix)) return [];
    if (!entry.isFile()) throw Error("Coverage requires regular project and report files");
    return [full];
  });
}
const projects = ["tests/unit", "tests/integration"].flatMap((dir) => files(dir, ".csproj")).sort();
const sourceProjects = ["src/shared", "src/services"]
  .flatMap((dir) => files(dir, ".csproj"))
  .map((file) => {
    const xml = fs.readFileSync(file, "utf8");
    return {
      file: path.relative(root, file).replaceAll("\\", "/"),
      name:
        xml.match(/<AssemblyName>([^<]+)<\/AssemblyName>/)?.[1] ?? path.basename(file, ".csproj"),
    };
  })
  .sort((left, right) => left.file.localeCompare(right.file));
const assemblies = sourceProjects.map(({ name }) => name).sort();
assert(projects.length && assemblies.length, "Coverage scope must not be empty");
const incremental = process.argv.includes("--incremental");
const writeCache = incremental || process.argv.includes("--seed-cache");
const reportsOnly = process.argv.includes("--reports-only");
assert(!(incremental && reportsOnly), "Incremental coverage requires test execution");
if (reportsOnly) fs.rmSync(path.join(output, "summary.json"), { force: true });
else fs.rmSync(output, { recursive: true, force: true });
const inputs = writeCache ? coverageFiles(root) : [];
const projectFiles = projects.map((file) => path.relative(root, file).replaceAll("\\", "/"));
const directories = projectFiles.map((file) => path.join(output, path.basename(file, ".csproj")));
assert.equal(new Set(directories).size, projects.length, "Coverage project names must be unique");
const dotnetVersion = writeCache
  ? execFileSync("dotnet", ["--version"], { encoding: "utf8" }).trim()
  : "";

// AppHost.UnitTests references only Aspire. Require real instrumentation for that suite,
// without adding orchestration to the src/shared + src/services baseline below.
function instrumentation(project) {
  return project === "tests/unit/AppHost.UnitTests/AppHost.UnitTests.csproj"
    ? [
        ...sourceProjects,
        {
          name: "Teck.Cloud.AppHost",
          file: "src/aspire/Teck.Cloud.AppHost/Teck.Cloud.AppHost.csproj",
        },
      ]
    : sourceProjects;
}

function cacheReport(relative, report) {
  try {
    saveReport(
      root,
      relative,
      report,
      instrumentation(relative),
      projectFiles,
      inputs,
      dotnetVersion,
    );
  } catch (error) {
    console.warn(`${relative}: Coverage cache unavailable (${error.code ?? error.name})`);
  }
}

function readReport(directory, sources) {
  const matches = fs.existsSync(directory)
    ? files(directory, ".json").filter((file) => /^coverage\..+\.json$/.test(path.basename(file)))
    : [];
  if (matches.length !== 1) throw Error(`Expected one coverage report, found ${matches.length}`);
  const report = JSON.parse(fs.readFileSync(matches[0], "utf8"));
  validateReport(report, sources);
  return report;
}

const cancellation = new AbortController();
const cancel = (signal) => {
  process.exitCode = signal === "SIGINT" ? 130 : 143;
  cancellation.abort(new Error(`Coverage cancelled (${signal})`));
};
process.on("SIGINT", cancel);
process.on("SIGTERM", cancel);
const { signal } = cancellation;

async function collect(index, project, failures) {
  const directory = directories[index];
  const sources = instrumentation(project);
  if (reportsOnly) return readReport(directory, sources);
  const cached =
    incremental && cachedReport(root, project, sources, projectFiles, inputs, dotnetVersion);
  if (cached) {
    fs.mkdirSync(directory, { recursive: true });
    fs.writeFileSync(path.join(directory, "coverage.cached.json"), JSON.stringify(cached));
    console.log(`${project}: Reused coverage report`);
    return cached;
  }
  console.log(`${project}: Running coverage`);
  const staging = path.join(output, ".pending", path.basename(directory));
  await dotnet(
    [
      "run",
      "--no-build",
      "-c",
      "Release",
      "--project",
      projects[index],
      "--",
      "--coverlet",
      "--coverlet-output-format",
      "json",
      ...sources
        .map(({ name }) => name)
        .sort()
        .flatMap((name) => ["--coverlet-include", `[${name}]*`]),
      "--results-directory",
      staging,
    ],
    signal,
    {
      project,
      failures,
      timeout: path.basename(project) === "Commerce.IntegrationTests.csproj" ? 1_200_000 : 600_000,
    },
  );
  signal.throwIfAborted();
  const report = readReport(staging, sources);
  // Only successful, validated runs can supply a report for later --reports-only imports.
  fs.renameSync(staging, directory);
  if (writeCache) cacheReport(project, report);
  return report;
}

const results = projectFiles.map(() => ({ status: "NOT RUN" }));
async function runProjects(pending) {
  while (!signal.aborted) {
    const next = pending.next();
    if (next.done) return;
    const [index, project] = next.value;
    const failures = new Set();
    try {
      const report = await collect(index, project, failures);
      results[index] = { status: "PASS", report };
    } catch (error) {
      if (signal.aborted) {
        results[index] = { status: "CANCELLED" };
        return;
      }
      const detail =
        error instanceof SyntaxError
          ? "Invalid coverage report: malformed JSON"
          : (error.code ?? error.message);
      const names = failures.size ? `; failed: ${[...failures].join(", ")}` : "";
      results[index] = { status: `FAIL (${detail}${names})` };
      console.error(`${project}: ${detail}${names}\n${project}: ${rerun(project, failures)}`);
    }
  }
}

try {
  if (!reportsOnly) {
    fs.mkdirSync(output, { recursive: true });
    await prepareCoverage(signal, { restored: process.argv.includes("--no-restore") });
  }
  const pending = projectFiles.entries();
  await Promise.all([runProjects(pending), runProjects(pending)]);
} finally {
  process.off("SIGINT", cancel);
  process.off("SIGTERM", cancel);
  for (const [index, result] of results.entries())
    console.log(`${projectFiles[index]}: ${result.status}`);
}
signal.throwIfAborted();
assert(
  results.every(({ report }) => report),
  "Coverage incomplete; refusing partial aggregation",
);
const reports = results.map(({ report }) => report);
const result = percentages(mergeReports(reports), assemblies);
fs.writeFileSync(path.join(output, "summary.json"), `${JSON.stringify(result, null, 2)}\n`);
let previous;
if (process.env.NX_BASE) {
  // The initial gate has no baseline in the base revision. Other Git errors still fail.
  const listing = execFileSync("git", ["ls-tree", process.env.NX_BASE, "--", baselinePath], {
    encoding: "utf8",
  });
  if (listing.trim())
    previous = JSON.parse(
      execFileSync("git", ["show", `${process.env.NX_BASE}:${baselinePath}`], { encoding: "utf8" }),
    );
}
if (process.argv.includes("--update-baseline")) {
  // Serialize baseline updates and publish only a complete, validated replacement.
  const lockPath = `${baselinePath}.lock`;
  const lock = fs.openSync(lockPath, "wx");
  try {
    try {
      let current;
      try {
        current = fs.readFileSync(baselinePath, "utf8");
      } catch (error) {
        if (error.code !== "ENOENT") throw error;
      }
      if (current !== undefined) verifyBaseline(result, JSON.parse(current));
      if (previous) verifyBaseline(result, previous);
      fs.writeFileSync(lock, `${JSON.stringify(result, null, 2)}\n`);
    } finally {
      fs.closeSync(lock);
    }
    fs.renameSync(lockPath, baselinePath);
  } catch (error) {
    fs.rmSync(lockPath, { force: true });
    throw error;
  }
} else {
  const baseline = JSON.parse(fs.readFileSync(baselinePath, "utf8"));
  if (previous) verifyBaseline(baseline, previous);
  verifyBaseline(result, baseline);
  assert.deepEqual(
    result,
    baseline,
    "Coverage improved or scope changed: run bun run coverage:update and include the raised baseline",
  );
}
if (writeCache && reportsOnly) {
  // Imported reports must pass the complete current and previous baselines before caching.
  for (const [index, report] of reports.entries()) cacheReport(projectFiles[index], report);
}
console.table(result);
