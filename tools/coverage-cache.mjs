import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";

const cacheVersion = 3;
const cacheRoot = () =>
  process.env.TECK_COVERAGE_CACHE_DIR ??
  path.join(os.homedir(), ".cache", "teck-cloud-coverage-reports");
const normalized = (value) => value.replaceAll("\\", "/");
const keycloakProjects = new Set([
  "tests/integration/Commerce.IntegrationTests/Commerce.IntegrationTests.csproj",
  "tests/integration/Orders.IntegrationTests/Orders.IntegrationTests.csproj",
  "tests/integration/Licensing.IntegrationTests/Licensing.IntegrationTests.csproj",
  "tests/integration/CustomerGateway.IntegrationTests/CustomerGateway.IntegrationTests.csproj",
  "tests/integration/AdminGateway.IntegrationTests/AdminGateway.IntegrationTests.csproj",
  "tests/integration/SharedKernel.Infrastructure.IntegrationTests/SharedKernel.Infrastructure.IntegrationTests.csproj",
]);

function inside(root, file) {
  const relative = path.relative(root, file);
  if (relative.startsWith("..") || path.isAbsolute(relative))
    throw Error(`Coverage input escapes repository: ${file}`);
  return normalized(relative);
}

function referencedProjects(root, project, sources) {
  const visited = new Set();
  const links = new Set();
  const directories = new Set();
  const visit = (file) => {
    const relative = inside(root, file);
    if (!fs.existsSync(file)) throw Error(`Missing coverage project: ${relative}`);
    if (visited.has(relative)) return;
    visited.add(relative);
    directories.add(normalized(path.dirname(relative)));
    const xml = fs.readFileSync(file, "utf8");
    for (const [, include] of xml.matchAll(
      /<ProjectReference\b[^>]*\bInclude\s*=\s*["']([^"']+)["']/g,
    )) {
      visit(path.resolve(path.dirname(file), include.replaceAll(/[\\/]/g, path.sep)));
    }
    for (const [, include] of xml.matchAll(
      /<(?:Compile|Content|None|EmbeddedResource|AdditionalFiles|Protobuf)\b[^>]*\b(?:Include|Update)\s*=\s*["']([^"']+)["']/g,
    )) {
      for (const item of include.split(";")) {
        const native = item.trim().replaceAll(/[\\/]/g, path.sep);
        if (native.startsWith(`..${path.sep}`)) {
          links.add(inside(root, path.resolve(path.dirname(file), native)));
        }
      }
    }
  };
  visit(path.resolve(root, project));
  for (const file of sources) visit(path.resolve(root, file));
  return { directories: [...directories], links: [...links] };
}

function entries(value) {
  if (!value || typeof value !== "object" || Array.isArray(value))
    throw Error("Invalid coverage report: expected an object");
  const fields = Object.entries(value);
  if (!fields.length || fields.some(([key]) => !key.trim()))
    throw Error("Invalid coverage report: empty object or key");
  return fields;
}

const count = (value) => Number.isSafeInteger(value) && value >= 0;

// Validate the parts used by mergeReports before accepting fresh, imported or cached hits.
export function validateReport(report, assemblies) {
  const byName = new Map(assemblies.map(({ name, file }) => [name, file]));
  const sources = new Set();
  for (const [assembly, documents] of entries(report)) {
    const file = byName.get(assembly.replace(/\.dll$/, ""));
    if (!file) throw Error("Unknown instrumented assembly");
    sources.add(file);
    for (const [, classes] of entries(documents)) {
      for (const [, methods] of entries(classes)) {
        for (const [, method] of entries(methods)) {
          for (const [line, hits] of entries(method?.Lines)) {
            if (!/^[1-9]\d*$/.test(line) || !count(Number(line)) || !count(hits))
              throw Error("Invalid coverage report: malformed line hits");
          }
          if (
            !Array.isArray(method.Branches) ||
            !method.Branches.every((branch) =>
              [branch?.Offset, branch?.Path, branch?.Ordinal, branch?.Hits].every(count),
            )
          )
            throw Error("Invalid coverage report: malformed branches");
        }
      }
    }
  }
  return sources;
}

function included(relative, { directories, links }) {
  if (directories.includes(".")) return true;
  if (!relative.includes("/")) return true;
  if (
    /^(?:tests\/fixtures\/|tests\/shared\/|src\/aspire\/|src\/apps\/|src\/packages\/|deployment\/)/.test(
      relative,
    )
  )
    return true;
  if (/(?:^|\/)Directory\.(?:Build|Packages)\.(?:props|targets)$/.test(relative)) return true;
  if (
    /^(?:tools\/coverage(?:-cache|-lib|-process)?\.mjs|\.github\/workflows\/ci\.yml)$/.test(
      relative,
    )
  )
    return true;
  if (directories.some((directory) => relative.startsWith(`${directory}/`))) return true;
  if (relative.startsWith("docs/contracts/commerce/") && relative.endsWith(".md")) return false;
  return links.some((pattern) => path.matchesGlob(relative, pattern));
}

export function reportFingerprint(
  root,
  project,
  report,
  assemblies,
  projects,
  files,
  dotnetVersion,
) {
  const inputs = referencedProjects(root, project, validateReport(report, assemblies));
  const hash = createHash("sha256");
  hash.update(
    JSON.stringify({
      cacheVersion,
      project,
      report,
      assemblies,
      projects,
      platform: process.platform,
      arch: process.arch,
      node: process.version,
      dotnetVersion,
      keycloakFixture: keycloakProjects.has(project)
        ? process.env.GITHUB_ACTIONS === "true"
          ? "hosted"
          : "checkout"
        : undefined,
      environment: Object.fromEntries(
        [
          "CI",
          "TECK_KIND_MODE",
          "VERIFY_STATIC_HANDLERS",
          "PLAYWRIGHT_BROWSERS_PATH",
          "TECK_PLAYWRIGHT_CHANNEL",
          "TECK_REDIS_ADVERTISED_HOST",
          "TECK_CODEGEN_OUTPUT",
          "ASPNETCORE_ENVIRONMENT",
          "DOTNET_ENVIRONMENT",
        ].map((name) => [name, process.env[name] ?? null]),
      ),
    }),
  );
  for (const relative of files.filter((file) => included(file, inputs)).sort()) {
    const full = path.join(root, relative);
    const descriptor = fs.openSync(full, fs.constants.O_RDONLY | (fs.constants.O_NOFOLLOW ?? 0));
    try {
      if (!fs.fstatSync(descriptor).isFile())
        throw Error(`Coverage input is not a regular file: ${relative}`);
      hash.update(relative).update("\0").update(fs.readFileSync(descriptor)).update("\0");
    } finally {
      fs.closeSync(descriptor);
    }
  }
  return hash.digest("hex");
}

export function coverageFiles(root) {
  return execFileSync("git", ["ls-files", "--cached", "--others", "--exclude-standard", "-z"], {
    cwd: root,
  })
    .toString("utf8")
    .split("\0")
    .filter(Boolean)
    .map(normalized)
    .filter((file) => fs.existsSync(path.join(root, file)));
}

function cachePath(project) {
  return path.join(cacheRoot(), `${createHash("sha256").update(project).digest("hex")}.json`);
}

export function cachedReport(root, project, assemblies, projects, files, dotnetVersion) {
  try {
    const entry = JSON.parse(fs.readFileSync(cachePath(project), "utf8"));
    if (
      entry.version !== cacheVersion ||
      entry.project !== project ||
      !entry.report ||
      typeof entry.report !== "object"
    )
      return null;
    return entry.fingerprint ===
      reportFingerprint(root, project, entry.report, assemblies, projects, files, dotnetVersion)
      ? entry.report
      : null;
  } catch {
    return null;
  }
}

export function saveReport(root, project, report, assemblies, projects, files, dotnetVersion) {
  const entry = {
    version: cacheVersion,
    project,
    fingerprint: reportFingerprint(
      root,
      project,
      report,
      assemblies,
      projects,
      files,
      dotnetVersion,
    ),
    report,
  };
  const destination = cachePath(project);
  fs.mkdirSync(path.dirname(destination), { recursive: true });
  const temporary = `${destination}.${process.pid}.tmp`;
  try {
    fs.writeFileSync(temporary, JSON.stringify(entry));
    fs.renameSync(temporary, destination);
  } finally {
    fs.rmSync(temporary, { force: true });
  }
}
