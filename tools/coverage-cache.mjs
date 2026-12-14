import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";

const cacheVersion = 2;
const cacheRoot = () =>
  process.env.TECK_COVERAGE_CACHE_DIR ??
  path.join(os.homedir(), ".cache", "teck-cloud-coverage-reports");
const normalized = (value) => value.replaceAll("\\", "/");

function inside(root, file) {
  const relative = path.relative(root, file);
  if (relative.startsWith("..") || path.isAbsolute(relative))
    throw Error(`Coverage input escapes repository: ${file}`);
  return normalized(relative);
}

function referencedProjects(root, project) {
  const directories = new Set();
  const visit = (file) => {
    const relative = inside(root, file);
    if (!fs.existsSync(file)) throw Error(`Missing coverage project: ${relative}`);
    const directory = normalized(path.dirname(relative));
    if (directories.has(directory)) return;
    directories.add(directory);
    const xml = fs.readFileSync(file, "utf8");
    for (const [, include] of xml.matchAll(/<ProjectReference\b[^>]*\bInclude=["']([^"']+)["']/g)) {
      visit(path.resolve(path.dirname(file), include.replaceAll(/[\\/]/g, path.sep)));
    }
    for (const [, include] of xml.matchAll(
      /<(?:Compile|Content|None|EmbeddedResource|AdditionalFiles)\b[^>]*\b(?:Include|Update)=["']([^"']+)["']/g,
    )) {
      const native = include.replaceAll(/[\\/]/g, path.sep);
      if (!native.startsWith(`..${path.sep}`)) continue;
      const prefix = native.split(/[*?]/, 1)[0];
      const target = path.resolve(path.dirname(file), prefix);
      const parent = prefix.endsWith(path.sep) ? target : path.dirname(target);
      directories.add(inside(root, parent));
    }
  };
  visit(path.resolve(root, project));
  return directories;
}

function sourceDirectories(report, assemblies) {
  const byName = new Map(
    assemblies.map(({ name, file }) => [name, normalized(path.dirname(file))]),
  );
  const directories = new Set();
  for (const assembly of Object.keys(report)) {
    const directory = byName.get(assembly.replace(/\.dll$/, ""));
    if (!directory) throw Error(`Unknown instrumented assembly: ${assembly}`);
    directories.add(directory);
  }
  return directories;
}

function included(relative, directories) {
  if (directories.has(".")) return true;
  if (!relative.includes("/")) return true;
  if (
    /^(?:tests\/fixtures\/|tests\/shared\/|src\/aspire\/|src\/apps\/|src\/packages\/|deployment\/)/.test(
      relative,
    )
  )
    return true;
  if (/(?:^|\/)Directory\.(?:Build|Packages)\.(?:props|targets)$/.test(relative)) return true;
  if (/^(?:tools\/coverage(?:-cache|-lib)?\.mjs|\.github\/workflows\/ci\.yml)$/.test(relative))
    return true;
  return [...directories].some((directory) => relative.startsWith(`${directory}/`));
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
  const directories = referencedProjects(root, project);
  for (const directory of sourceDirectories(report, assemblies)) directories.add(directory);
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
  for (const relative of files.filter((file) => included(file, directories)).sort()) {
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
