// Review only newly introduced versions. GitHub's dependency graph supplies the
// license expression; package-specific binary terms require a separate watchlist.
const approved = new Set([
  "0BSD",
  "Apache-2.0",
  "BSD-2-Clause",
  "BSD-3-Clause",
  "CC0-1.0",
  "ISC",
  "MIT",
  "MIT-0",
  "Unlicense",
  "Zlib",
]);

const denied = new Set([
  "AGPL-1.0-only",
  "AGPL-1.0-or-later",
  "AGPL-1.0",
  "AGPL-3.0-only",
  "AGPL-3.0-or-later",
  "AGPL-3.0",
  "BUSL-1.1",
  "CC-BY-NC-4.0",
  "Commons-Clause",
  "GPL-2.0",
  "GPL-2.0-only",
  "GPL-2.0-or-later",
  "GPL-3.0",
  "GPL-3.0-only",
  "GPL-3.0-or-later",
  "Proprietary",
  "SSPL-1.0",
  "UNLICENSED",
]);

// SPDX on the source does not describe all terms of maintainer-built binaries.
const packageTerms = [
  {
    ecosystem: "nuget",
    matches: (name) => name === "verify" || name.startsWith("verify."),
    url: "https://github.com/VerifyTests/Verify/blob/main/docs/maintenance-fee.md",
  },
  {
    ecosystem: "nuget",
    matches: (name, version) => name === "fluentassertions" && Number(version.split(".")[0]) >= 8,
    url: "https://fluentassertions.com/introduction",
  },
];

function classifyLicense(expression) {
  if (typeof expression !== "string" || !expression.trim()) return "warn";
  const tokens = expression.match(/\(|\)|\bAND\b|\bOR\b|\bWITH\b|[^\s()]+/g) ?? [];
  let cursor = 0;
  const atom = () => {
    const token = tokens[cursor++];
    if (token === "(") {
      const result = alternative();
      if (tokens[cursor++] !== ")") throw new Error("unclosed expression");
      return result;
    }
    if (!token || token === ")" || token === "AND" || token === "OR" || token === "WITH") {
      throw new Error("invalid expression");
    }
    let result =
      denied.has(token) || /^(proprietary|unlicensed)$/i.test(token)
        ? "deny"
        : approved.has(token)
          ? "allow"
          : "warn";
    if (tokens[cursor] === "WITH") {
      cursor += 2;
      result = "warn"; // An exception needs its own review.
    }
    return result;
  };
  const conjunction = () => {
    const parts = [atom()];
    while (tokens[cursor] === "AND") {
      cursor++;
      parts.push(atom());
    }
    return parts.includes("deny") ? "deny" : parts.includes("warn") ? "warn" : "allow";
  };
  const alternative = () => {
    const parts = [conjunction()];
    while (tokens[cursor] === "OR") {
      cursor++;
      parts.push(conjunction());
    }
    return parts.includes("allow") ? "allow" : parts.includes("warn") ? "warn" : "deny";
  };
  try {
    const result = alternative();
    return cursor === tokens.length ? result : "warn";
  } catch {
    return "warn";
  }
}

function checkChanges(changes) {
  if (!Array.isArray(changes)) throw new Error("Dependency Review output must be an array");
  const findings = [];
  for (const change of changes) {
    if (change.change_type !== "added") continue;
    const name = String(change.name ?? "");
    const version = String(change.version ?? "");
    const ecosystem = String(change.ecosystem ?? "").toLowerCase();
    const dependency = `${ecosystem}/${name}@${version}`;
    const classification = classifyLicense(change.license);
    if (classification === "deny") {
      findings.push({
        level: "error",
        message: `${dependency}: disallowed license ${change.license}`,
      });
    } else if (classification === "warn") {
      findings.push({
        level: "warning",
        message: `${dependency}: unknown or unreviewed license ${change.license ?? "(missing)"}`,
      });
    }
    for (const term of packageTerms) {
      if (ecosystem === term.ecosystem && term.matches(name.toLowerCase(), version)) {
        findings.push({
          level: "warning",
          message: `${dependency}: review package binary/maintenance terms: ${term.url}`,
        });
      }
    }
  }
  return findings;
}

function run() {
  const raw = process.env.DEPENDENCY_CHANGES;
  // A successful Dependency Review action emits no output when the diff is empty.
  const findings = checkChanges(raw ? JSON.parse(raw) : []);
  for (const { level, message } of findings) {
    console.log(
      `::${level}::${message.replaceAll("%", "%25").replaceAll("\r", "%0D").replaceAll("\n", "%0A")}`,
    );
  }
  if (findings.some(({ level }) => level === "error")) process.exitCode = 1;
}

if (import.meta.main) {
  try {
    run();
  } catch (error) {
    console.error(`License review could not process Dependency Review output: ${error.message}`);
    process.exitCode = 1;
  }
}

export { checkChanges, classifyLicense };
