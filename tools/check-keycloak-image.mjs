import { createHash } from "node:crypto";
import { appendFileSync, readFileSync } from "node:fs";
import process from "node:process";

const SCHEMA_VERSION = 2;
const PINNED_TRIVY_VERSION = "0.76.2";
const HEX40 = /^[0-9a-f]{40}$/u;
const HEX64 = /^[0-9a-f]{64}$/u;
const IMAGE_ID = /^sha256:[0-9a-f]{64}$/u;
const PLATFORM = /^[a-z0-9][a-z0-9._-]*\/[a-z0-9][a-z0-9._-]*$/u;
const EVIDENCE_KEYS = [
  "checkout",
  "dbSnapshot",
  "eventSha",
  "imageId",
  "platform",
  "policyCommit",
  "prBase",
  "prHead",
  "reportSha256",
  "trivyVersion",
];
const DB_SNAPSHOT_KEYS = ["javaManifestSha256", "vulnerabilityManifestSha256"];
const PACKAGE_CLASSES = new Set(["os-pkgs", "lang-pkgs"]);
const SEVERITIES = new Set(["UNKNOWN", "LOW", "MEDIUM", "HIGH", "CRITICAL"]);
const STATUSES = new Set([
  "fixed",
  "unknown",
  "not_affected",
  "affected",
  "will_not_fix",
  "fix_deferred",
  "end_of_life",
  "under_investigation",
]);
const MAX_SUMMARY_ROWS = 20;
const MAX_IDENTIFIER_LENGTH = 80;
const SUMMARY_HEADINGS = [
  "### Blocking findings",
  "### No published package fix",
  "### Approved vendor-image exceptions",
  "### Other findings (see full report)",
];
const EVIDENCE_FAILURE_PREFIX = "Keycloak vulnerability evidence invalid or unavailable: ";

export class EvidenceError extends Error {
  constructor(message) {
    super(message);
    this.name = "EvidenceError";
  }
}

export function evaluateKeycloakGate(input) {
  if (!isPlainObject(input)) throw new EvidenceError("evidence input is missing");
  const platform = validateEvidence(input.image);
  const parsed = validateReport(input.report);
  if (parsed.metadata.imageId !== input.image.imageId) {
    throw new EvidenceError("report image identity does not match the evidence receipt");
  }
  if (
    parsed.metadata.platform.os !== platform.os ||
    parsed.metadata.platform.architecture !== platform.architecture
  ) {
    throw new EvidenceError("report platform does not match the evidence receipt");
  }
  const classified = classify(parsed.entries);
  return {
    blocking: classified.blocking.map((entry) => entry.row),
    noPublishedFix: classified.noPublishedFix.map((entry) => entry.row),
    exceptions: [],
    other: classified.other.map((entry) => entry.row),
  };
}

export function compareNativeBlocking(input) {
  if (!isPlainObject(input)) throw new EvidenceError("evidence input is missing");
  const parsed = validateReport(input.report);
  const native = validateReport(input.native);
  if (native.metadata.imageId !== parsed.metadata.imageId) {
    throw new EvidenceError("native vulnerability report image identity does not match");
  }
  if (!sameStringArray(native.metadata.diffIds, parsed.metadata.diffIds)) {
    throw new EvidenceError("native vulnerability report layers do not match");
  }
  if (
    native.metadata.platform.os !== parsed.metadata.platform.os ||
    native.metadata.platform.architecture !== parsed.metadata.platform.architecture
  ) {
    throw new EvidenceError("native vulnerability report platform does not match");
  }
  const expected = classify(parsed.entries)
    .blocking.map((entry) => entry.identity)
    .sort();
  // The native reference scan is already filtered by Trivy's --ignore-unfixed
  // policy, so every validated native row is a native blocking row. Do not
  // re-classify them here: that could drop exactly the row this comparison
  // exists to detect.
  const actual = native.entries.map((entry) => entry.identity).sort();
  return {
    matches: sameStringArray(expected, actual),
    expected,
    actual,
  };
}

function validateEvidence(image) {
  if (!isPlainObject(image)) throw new EvidenceError("evidence receipt is malformed");
  if (!sameStringArray(Object.keys(image).sort(), EVIDENCE_KEYS)) {
    throw new EvidenceError("evidence receipt keys are incomplete or unexpected");
  }
  if (typeof image.checkout !== "string" || !HEX40.test(image.checkout)) {
    throw new EvidenceError("evidence checkout is not a full commit SHA");
  }
  if (typeof image.eventSha !== "string" || !HEX40.test(image.eventSha)) {
    throw new EvidenceError("evidence event SHA is not a full commit SHA");
  }
  if (image.checkout !== image.eventSha) {
    throw new EvidenceError("evidence checkout and event SHA differ");
  }
  const headIsNull = image.prHead === null;
  const baseIsNull = image.prBase === null;
  if (headIsNull !== baseIsNull) {
    throw new EvidenceError("evidence pull request SHAs are invalid");
  }
  if (!headIsNull) {
    if (typeof image.prHead !== "string" || !HEX40.test(image.prHead)) {
      throw new EvidenceError("evidence pull request SHAs are invalid");
    }
    if (typeof image.prBase !== "string" || !HEX40.test(image.prBase)) {
      throw new EvidenceError("evidence pull request SHAs are invalid");
    }
  }
  if (typeof image.imageId !== "string" || !IMAGE_ID.test(image.imageId)) {
    throw new EvidenceError("evidence image identity is invalid");
  }
  const platform = parsePlatform(image.platform);
  if (typeof image.reportSha256 !== "string" || !HEX64.test(image.reportSha256)) {
    throw new EvidenceError("evidence report hash is invalid");
  }
  if (image.trivyVersion !== PINNED_TRIVY_VERSION) {
    throw new EvidenceError("evidence scanner version is not the pinned version");
  }
  if (image.policyCommit !== null) {
    if (typeof image.policyCommit !== "string" || !HEX40.test(image.policyCommit)) {
      throw new EvidenceError("evidence policy commit is invalid");
    }
  }
  if (!isPlainObject(image.dbSnapshot)) {
    throw new EvidenceError("evidence database snapshot is malformed");
  }
  if (!sameStringArray(Object.keys(image.dbSnapshot).sort(), DB_SNAPSHOT_KEYS)) {
    throw new EvidenceError("evidence database snapshot keys are incomplete or unexpected");
  }
  for (const key of DB_SNAPSHOT_KEYS) {
    if (typeof image.dbSnapshot[key] !== "string" || !HEX64.test(image.dbSnapshot[key])) {
      throw new EvidenceError("evidence database snapshot digest is invalid");
    }
  }
  return platform;
}

function validateReport(report) {
  if (!isPlainObject(report))
    throw new EvidenceError("vulnerability report is missing or malformed");
  if (report.SchemaVersion !== SCHEMA_VERSION) {
    throw new EvidenceError("vulnerability report schema version is unsupported");
  }
  assertNoSecretContent(report);
  const metadata = validateMetadata(report.Metadata);
  const entries = validateResults(report.Results);
  return { metadata, entries };
}

function validateMetadata(metadata) {
  if (!isPlainObject(metadata)) throw new EvidenceError("vulnerability report metadata is missing");
  const imageId = normalizeImageId(metadata.ImageID);
  if (!Array.isArray(metadata.DiffIDs) || metadata.DiffIDs.length === 0) {
    throw new EvidenceError("vulnerability report layer identity is missing or malformed");
  }
  for (const diffId of metadata.DiffIDs) {
    if (typeof diffId !== "string" || !IMAGE_ID.test(diffId)) {
      throw new EvidenceError("vulnerability report layer identity is missing or malformed");
    }
  }
  const imageConfig = metadata.ImageConfig;
  if (!isPlainObject(imageConfig)) {
    throw new EvidenceError("vulnerability report image config is missing or malformed");
  }
  if (
    typeof imageConfig.os !== "string" ||
    typeof imageConfig.architecture !== "string" ||
    !PLATFORM.test(`${imageConfig.os}/${imageConfig.architecture}`)
  ) {
    throw new EvidenceError("vulnerability report platform is missing or malformed");
  }
  const osMetadata = metadata.OS;
  if (!isPlainObject(osMetadata)) {
    throw new EvidenceError("vulnerability report OS metadata is missing or malformed");
  }
  if (typeof osMetadata.Family !== "string" || osMetadata.Family.trim() === "") {
    throw new EvidenceError("vulnerability report OS metadata is missing or malformed");
  }
  if (typeof osMetadata.Name !== "string" || osMetadata.Name.trim() === "") {
    throw new EvidenceError("vulnerability report OS metadata is missing or malformed");
  }
  return {
    imageId,
    diffIds: metadata.DiffIDs,
    platform: { os: imageConfig.os, architecture: imageConfig.architecture },
  };
}

function validateResults(results) {
  if (!Array.isArray(results) || results.length === 0) {
    throw new EvidenceError("vulnerability report results are missing");
  }
  const entries = [];
  const identities = new Set();
  let osPackageTargets = 0;
  for (const result of results) {
    if (!isPlainObject(result)) throw new EvidenceError("vulnerability report target is invalid");
    const target = requireIdentityString(result.Target, "vulnerability report target is invalid");
    if (typeof result.Class !== "string" || !PACKAGE_CLASSES.has(result.Class)) {
      if (typeof result.Class === "string" && result.Class.toLowerCase() === "secret") {
        throw new EvidenceError("secret scan results are not allowed");
      }
      throw new EvidenceError("vulnerability report package class is invalid");
    }
    if (result.Class === "os-pkgs") osPackageTargets += 1;
    const type = requireIdentityString(result.Type, "vulnerability report package type is invalid");
    const vulnerabilities = result.Vulnerabilities;
    if (vulnerabilities === undefined || vulnerabilities === null) continue;
    if (!Array.isArray(vulnerabilities)) {
      throw new EvidenceError("vulnerability findings are malformed");
    }
    for (const vulnerability of vulnerabilities) {
      const entry = normalizeVulnerability(target, result.Class, type, vulnerability);
      if (identities.has(entry.duplicateKey)) {
        throw new EvidenceError("vulnerability report contains duplicate finding identities");
      }
      identities.add(entry.duplicateKey);
      entries.push(entry);
    }
  }
  if (osPackageTargets === 0) {
    throw new EvidenceError("vulnerability report has no OS package target");
  }
  return entries;
}

function normalizeVulnerability(target, packageClass, type, vulnerability) {
  if (!isPlainObject(vulnerability)) {
    throw new EvidenceError("vulnerability findings are malformed");
  }
  const vulnerabilityId = requireIdentityString(
    vulnerability.VulnerabilityID,
    "vulnerability identifier is invalid",
  );
  const packageName = requireIdentityString(
    vulnerability.PkgName,
    "vulnerability package name is invalid",
  );
  const installedVersion = requireIdentityString(
    vulnerability.InstalledVersion,
    "vulnerability installed version is invalid",
  );
  if (typeof vulnerability.Severity !== "string" || !SEVERITIES.has(vulnerability.Severity)) {
    throw new EvidenceError("vulnerability severity is invalid");
  }
  const status = normalizeStatus(vulnerability.Status);
  const fixedVersion = optionalString(vulnerability.FixedVersion);
  const pkgId = optionalString(vulnerability.PkgID);
  const pkgPath = optionalString(vulnerability.PkgPath);
  validateLayer(vulnerability.Layer);
  const severity = vulnerability.Severity;
  if (
    (severity === "HIGH" || severity === "CRITICAL") &&
    status === "fixed" &&
    fixedVersion.trim() === ""
  ) {
    throw new EvidenceError("fixed high severity vulnerability is missing a fixed version");
  }
  const identityParts = [
    target,
    packageClass,
    type,
    vulnerabilityId,
    pkgId,
    packageName,
    pkgPath,
    installedVersion,
    fixedVersion,
  ];
  return {
    identity: identityParts.join("|"),
    duplicateKey: JSON.stringify(identityParts),
    row: {
      target,
      class: packageClass,
      type,
      vulnerabilityId,
      packageName,
      installedVersion,
      fixedVersion,
      severity,
      status,
    },
  };
}

function normalizeStatus(value) {
  if (value === undefined || value === null || value === "") return "unknown";
  if (typeof value !== "string" || !STATUSES.has(value)) {
    throw new EvidenceError("vulnerability status is invalid");
  }
  return value;
}

function optionalString(value) {
  if (value === undefined) return "";
  if (typeof value !== "string" || value.includes("|")) {
    throw new EvidenceError("vulnerability finding contains a malformed optional field");
  }
  return value;
}

function validateLayer(layer) {
  if (layer === undefined) return;
  if (typeof layer === "string") return;
  // Trivy image reports emit Layer as an object with optional Digest/DiffID fields.
  if (!isPlainObject(layer)) {
    throw new EvidenceError("vulnerability finding layer is malformed");
  }
  for (const [key, value] of Object.entries(layer)) {
    if (key !== "Digest" && key !== "DiffID") {
      throw new EvidenceError("vulnerability finding layer is malformed");
    }
    if (typeof value !== "string" || !IMAGE_ID.test(value)) {
      throw new EvidenceError("vulnerability finding layer is malformed");
    }
  }
}

function classify(entries) {
  const blocking = [];
  const noPublishedFix = [];
  const other = [];
  for (const entry of entries) {
    const { row } = entry;
    const highSeverity = row.severity === "HIGH" || row.severity === "CRITICAL";
    const hasFix = row.fixedVersion.trim() !== "";
    if (highSeverity && row.status === "fixed" && hasFix) {
      blocking.push(entry);
    } else if (highSeverity && row.status !== "fixed" && !hasFix) {
      noPublishedFix.push(entry);
    } else {
      other.push(entry);
    }
  }
  return { blocking, noPublishedFix, other };
}

function assertNoSecretContent(report) {
  const pending = [report];
  while (pending.length > 0) {
    const current = pending.pop();
    if (Array.isArray(current)) {
      for (const item of current) pending.push(item);
      continue;
    }
    if (!isPlainObject(current)) continue;
    for (const [key, value] of Object.entries(current)) {
      if (key.toLowerCase().includes("secret")) {
        throw new EvidenceError("secret-shaped report fields are not allowed");
      }
      if (key === "Class" && typeof value === "string" && value.toLowerCase() === "secret") {
        throw new EvidenceError("secret scan results are not allowed");
      }
      if (typeof value === "object" && value !== null) pending.push(value);
    }
  }
}

function normalizeImageId(value) {
  if (typeof value === "string" && IMAGE_ID.test(value)) return value;
  if (typeof value === "string" && HEX64.test(value)) return `sha256:${value}`;
  throw new EvidenceError("vulnerability report image identity is invalid");
}

function parsePlatform(value) {
  if (typeof value !== "string" || !PLATFORM.test(value)) {
    throw new EvidenceError("evidence platform is invalid");
  }
  const separator = value.indexOf("/");
  return { os: value.slice(0, separator), architecture: value.slice(separator + 1) };
}

function requireIdentityString(value, reason) {
  if (typeof value !== "string" || value.trim() === "" || value.includes("|")) {
    throw new EvidenceError(reason);
  }
  return value;
}

function isPlainObject(value) {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function sameStringArray(left, right) {
  return (
    Array.isArray(left) &&
    Array.isArray(right) &&
    left.length === right.length &&
    left.every((value, index) => value === right[index])
  );
}

function parseOptions(argv) {
  const options = {};
  for (let index = 0; index < argv.length; index += 1) {
    const argument = argv[index];
    if (!argument.startsWith("--")) throw new EvidenceError("unexpected command line argument");
    const name = argument.slice(2);
    if (name === "validate-only") {
      if (options.validateOnly !== undefined) {
        throw new EvidenceError("duplicate command line option");
      }
      options.validateOnly = true;
      continue;
    }
    if (!["report", "evidence", "native"].includes(name)) {
      throw new EvidenceError("unknown command line option");
    }
    if (options[name] !== undefined) throw new EvidenceError("duplicate command line option");
    const value = argv[index + 1];
    if (value === undefined || value.startsWith("--")) {
      throw new EvidenceError("command line option is missing a value");
    }
    options[name] = value;
    index += 1;
  }
  if (options.report === undefined || options.evidence === undefined) {
    throw new EvidenceError("report and evidence paths are required");
  }
  return options;
}

function readJson(path, unavailableReason, invalidReason) {
  let bytes;
  try {
    bytes = readFileSync(path);
  } catch {
    throw new EvidenceError(unavailableReason);
  }
  let value;
  try {
    value = JSON.parse(bytes.toString("utf8"));
  } catch {
    throw new EvidenceError(invalidReason);
  }
  return { bytes, value };
}

function boundedIdentifier(value) {
  const text = String(value).replace(/[^A-Za-z0-9._:+~@/-]/gu, "?");
  return text.length > MAX_IDENTIFIER_LENGTH ? `${text.slice(0, MAX_IDENTIFIER_LENGTH)}...` : text;
}

function formatRow(row) {
  const fixed = row.fixedVersion.trim() === "" ? "" : ` -> ${boundedIdentifier(row.fixedVersion)}`;
  return `${boundedIdentifier(row.vulnerabilityId)} ${boundedIdentifier(row.packageName)} ${boundedIdentifier(row.installedVersion)}${fixed} (${boundedIdentifier(row.severity)}, ${boundedIdentifier(row.status)})`;
}

function renderSection(heading, rows) {
  const lines = [heading, `count=${rows.length}`];
  for (const row of rows.slice(0, MAX_SUMMARY_ROWS)) lines.push(`- ${formatRow(row)}`);
  if (rows.length > MAX_SUMMARY_ROWS) {
    lines.push(`- and ${rows.length - MAX_SUMMARY_ROWS} more`);
  }
  return lines.join("\n");
}

function renderSummary(result) {
  const buckets = [result.blocking, result.noPublishedFix, result.exceptions, result.other];
  return SUMMARY_HEADINGS.map((heading, index) => renderSection(heading, buckets[index])).join(
    "\n\n",
  );
}

function appendToStepSummary(section) {
  const summaryPath = process.env.GITHUB_STEP_SUMMARY;
  if (!summaryPath) return;
  appendFileSync(summaryPath, `\n${section}\n`);
}

function run(argv) {
  const options = parseOptions(argv);
  const report = readJson(
    options.report,
    "vulnerability report is unavailable",
    "vulnerability report is not valid JSON",
  );
  const evidence = readJson(
    options.evidence,
    "evidence receipt is unavailable",
    "evidence receipt is not valid JSON",
  );
  const result = evaluateKeycloakGate({ report: report.value, image: evidence.value });
  const reportSha256 = createHash("sha256").update(report.bytes).digest("hex");
  if (reportSha256 !== evidence.value.reportSha256) {
    throw new EvidenceError("report hash does not match the evidence receipt");
  }
  if (options.native !== undefined) {
    const native = readJson(
      options.native,
      "native vulnerability report is unavailable",
      "native vulnerability report is not valid JSON",
    );
    const comparison = compareNativeBlocking({ report: report.value, native: native.value });
    if (!comparison.matches) {
      throw new EvidenceError(
        `native blocking findings do not match (expected ${comparison.expected.length}, actual ${comparison.actual.length})`,
      );
    }
  }
  if (options.validateOnly === true) {
    process.stdout.write("Keycloak vulnerability evidence validation PASS\n");
    return 0;
  }
  const summary = renderSummary(result);
  try {
    appendToStepSummary(summary);
  } catch {
    throw new EvidenceError("CI summary could not be written");
  }
  process.stdout.write(`${summary}\n`);
  return result.blocking.length > 0 ? 1 : 0;
}

function fail(reason, { summary = true } = {}) {
  const line = `${EVIDENCE_FAILURE_PREFIX}${reason}`;
  if (summary) {
    try {
      appendToStepSummary(`### Keycloak vulnerability evidence invalid or unavailable\n${reason}`);
    } catch {
      // The evidence failure already decides the exit code.
    }
  }
  process.stdout.write(`${line}\n`);
  return 2;
}

if (import.meta.main) {
  const validateOnly = process.argv.includes("--validate-only");
  let exitCode;
  try {
    exitCode = run(process.argv.slice(2));
  } catch (error) {
    const reason =
      error instanceof EvidenceError ? error.message : "unexpected operational failure";
    exitCode = fail(reason, { summary: !validateOnly });
  }
  process.exitCode = exitCode;
}
