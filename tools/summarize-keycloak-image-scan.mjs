import { appendFileSync, lstatSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import path from "node:path";

const SUMMARY_HEADING = "### Keycloak image scan";
const CLASS_ERROR = "Scanner or report error";
const CLASS_PASSED = "Passed: no blocking findings";
const CLASS_BLOCKING = "Blocking findings reported";

const STEP_PROVENANCE = "Verify Keycloak image provenance";
const STEP_ALL = "Record all Keycloak image vulnerabilities";
const STEP_FIXABLE = "Record fixable Keycloak image vulnerabilities";
const STEP_RECHECK = "Recheck Keycloak image identity before the native gate";
const STEP_GATE = "Gate fixable Keycloak image vulnerabilities";

const REASON_UNREADABLE = "report missing or unreadable";
const REASON_INVALID = "report invalid";
const REASON_IMAGE_MISMATCH = "report image mismatch";
const REASON_DISAGREE = "scan outcome and report disagree";

const RULE_OS_PACKAGE = "OsPackageVulnerability";
const RULE_LANGUAGE_PACKAGE = "LanguageSpecificPackageVulnerability";
const OTHER_RULE_NAMES = new Set(["Misconfiguration", "Secret", "License", "UnknownIssue"]);

const SOURCE_LABEL = "org.teck.cloud.source-sha256";
const PROVENANCE_KEYS = [
  "checkout",
  "parents",
  "imageRef",
  "imageId",
  "baseImage",
  "sourceFingerprint",
  "runId",
  "runAttempt",
];
const SHA_PATTERN = /^[0-9a-f]{40}$/;
const IMAGE_ID_PATTERN = /^sha256:[0-9a-f]{64}$/;
const FINGERPRINT_PATTERN = /^[0-9a-f]{64}$/;
const BASE_IMAGE_PATTERN = /^[^\s@]+:[^\s@/]+@sha256:[0-9a-f]{64}$/u;
const RUN_ID_PATTERN = /^[0-9]+$/;

const MAX_RENDERED_CODE_POINTS = 128;
const MAX_RENDERED_ROWS = 100;

let evidenceCleanupFailed = false;

const ESCAPED_CODE_POINTS = new Map([
  [0x26, "&#38;"],
  [0x3c, "&#60;"],
  [0x3e, "&#62;"],
  [0x22, "&#34;"],
  [0x27, "&#39;"],
  [0x7c, "&#124;"],
  [0x60, "&#96;"],
  [0x2a, "&#42;"],
  [0x5f, "&#95;"],
  [0x7e, "&#126;"],
  [0x5b, "&#91;"],
  [0x5d, "&#93;"],
  [0x28, "&#40;"],
  [0x29, "&#41;"],
  [0x7b, "&#123;"],
  [0x7d, "&#125;"],
  [0x23, "&#35;"],
  [0x21, "&#33;"],
  [0x5c, "&#92;"],
  [0x5e, "&#94;"],
  [0x24, "&#36;"],
  [0x40, "&#64;"],
]);

function isPlainObject(value) {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function hasExactKeys(value, keys) {
  const actual = Object.keys(value).sort();
  const expected = [...keys].sort();
  return actual.length === expected.length && actual.every((key, index) => key === expected[index]);
}

function isNonBlank(value) {
  return typeof value === "string" && value.trim() !== "";
}

function requiredString(value) {
  return isNonBlank(value) ? value : null;
}

function optionalString(object, key) {
  if (!Object.hasOwn(object, key)) return "";
  const value = object[key];
  return typeof value === "string" ? value : null;
}

function readUtf8(filePath) {
  if (!filePath) return { ok: false };
  try {
    const text = readFileSync(filePath, "utf8");
    return isNonBlank(text) ? { ok: true, text } : { ok: false };
  } catch {
    return { ok: false };
  }
}

function parseJson(text) {
  try {
    return { ok: true, value: JSON.parse(text) };
  } catch {
    return { ok: false };
  }
}

function isRealDirectory(directory) {
  if (!directory) return false;
  try {
    return lstatSync(directory).isDirectory();
  } catch {
    return false;
  }
}

function discardEvidence(filePath) {
  if (!filePath) return true;
  try {
    rmSync(filePath, { recursive: true, force: true });
    return true;
  } catch {
    evidenceCleanupFailed = true;
    return false;
  }
}

function writeExclusiveUtf8(filePath, contents) {
  if (!filePath) return false;
  try {
    writeFileSync(filePath, contents, { encoding: "utf8", flag: "wx", mode: 0o600 });
    return true;
  } catch {
    // A destination that existed before this invocation, or a partial write,
    // must not remain selectable by the fixed evidence upload paths.
    discardEvidence(filePath);
    return false;
  }
}

function writeJson(filePath, value) {
  try {
    return writeExclusiveUtf8(filePath, `${JSON.stringify(value, null, 2)}\n`);
  } catch {
    return false;
  }
}

function writeStepOutput(filePath, name, value) {
  if (!filePath) return false;
  try {
    appendFileSync(filePath, `${name}=${value}\n`, { encoding: "utf8" });
    return true;
  } catch {
    return false;
  }
}

function reportSafe(message) {
  process.stderr.write(`::error::${message}\n`);
}

function displayOutcome(outcome) {
  return outcome.trim() === "" ? "unset" : outcome;
}

function escapeCodePoint(codePoint) {
  return ESCAPED_CODE_POINTS.get(codePoint) ?? String.fromCodePoint(codePoint);
}

function renderValue(value) {
  const flattened = String(value)
    .toWellFormed()
    .replace(/[\s\p{Cc}\p{Cf}\p{Zl}\p{Zp}]+/gu, " ")
    .trim();
  let rendered = "";
  let length = 0;
  for (const character of flattened) {
    const escaped = escapeCodePoint(character.codePointAt(0));
    const escapedLength = [...escaped].length;
    if (length + escapedLength > MAX_RENDERED_CODE_POINTS) break;
    rendered += escaped;
    length += escapedLength;
  }
  return rendered;
}

function compareText(left, right) {
  if (left < right) return -1;
  if (left > right) return 1;
  return 0;
}

function compareVulnerabilities(left, right) {
  for (const key of ["id", "severity", "package", "installed", "fixed"]) {
    const order = compareText(left[key], right[key]);
    if (order !== 0) return order;
  }
  return 0;
}

function artifactSha(sha) {
  return SHA_PATTERN.test(sha) ? sha : "unknown";
}

function loadProvenance(environment) {
  if (environment.provenanceOutcome !== "success") {
    return { verified: false, reason: "step did not succeed" };
  }
  const provenancePath = path.join(
    environment.cwd,
    ".artifacts",
    "security",
    "keycloak-image-provenance.json",
  );
  const read = readUtf8(provenancePath);
  if (!read.ok) return { verified: false, reason: REASON_UNREADABLE };
  const parsed = parseJson(read.text);
  if (!parsed.ok || !isPlainObject(parsed.value) || !hasExactKeys(parsed.value, PROVENANCE_KEYS)) {
    return { verified: false, reason: REASON_INVALID };
  }
  const value = parsed.value;
  if (!PROVENANCE_KEYS.every((key) => typeof value[key] === "string")) {
    return { verified: false, reason: REASON_INVALID };
  }
  const parents = value.parents.split(/\s+/).filter((token) => token !== "");
  if (
    !SHA_PATTERN.test(value.checkout) ||
    parents.length === 0 ||
    value.parents !== parents.join(" ") ||
    !parents.every((token) => SHA_PATTERN.test(token)) ||
    parents[0] !== value.checkout ||
    !IMAGE_ID_PATTERN.test(value.imageId) ||
    !FINGERPRINT_PATTERN.test(value.sourceFingerprint) ||
    !BASE_IMAGE_PATTERN.test(value.baseImage) ||
    !RUN_ID_PATTERN.test(value.runId) ||
    !RUN_ID_PATTERN.test(value.runAttempt) ||
    value.imageRef === "" ||
    /[\s\p{Cc}\p{Cf}]/u.test(value.imageRef)
  ) {
    return { verified: false, reason: REASON_INVALID };
  }
  if (
    environment.githubSha === "" ||
    environment.githubRunId === "" ||
    environment.githubRunAttempt === "" ||
    environment.imageRef === "" ||
    environment.imageId === "" ||
    value.checkout !== environment.githubSha ||
    value.runId !== environment.githubRunId ||
    value.runAttempt !== environment.githubRunAttempt ||
    value.imageRef !== environment.imageRef ||
    value.imageId !== environment.imageId
  ) {
    return { verified: false, reason: REASON_IMAGE_MISMATCH };
  }
  return {
    verified: true,
    checkout: value.checkout,
    parents: value.parents,
    imageRef: value.imageRef,
    imageId: value.imageId,
    baseImage: value.baseImage,
    sourceFingerprint: value.sourceFingerprint,
    runId: value.runId,
    runAttempt: value.runAttempt,
  };
}

function projectSupportingReport(filePath, outcome, provenance) {
  if (outcome !== "success") {
    return { status: "unavailable", reason: "step did not succeed" };
  }
  if (!provenance.verified) {
    return { status: "unavailable", reason: "image identity not verified" };
  }
  const read = readUtf8(filePath);
  if (!read.ok) {
    return { status: "unavailable", reason: "missing or unreadable" };
  }
  const parsed = parseJson(read.text);
  if (!parsed.ok || !isPlainObject(parsed.value)) {
    return { status: "invalid", reason: "malformed report" };
  }
  const report = parsed.value;
  const metadata = report.Metadata;
  if (!isPlainObject(metadata)) {
    return { status: "invalid", reason: "malformed report" };
  }
  const imageConfig = metadata.ImageConfig;
  const config = isPlainObject(imageConfig) ? imageConfig.config : null;
  const labels = isPlainObject(config) ? config.Labels : null;
  if (
    !isNonBlank(report.ArtifactName) ||
    !isNonBlank(metadata.ImageID) ||
    !isPlainObject(labels) ||
    !isNonBlank(labels[SOURCE_LABEL])
  ) {
    return { status: "invalid", reason: "malformed report" };
  }
  if (
    report.ArtifactName !== provenance.imageRef ||
    metadata.ImageID !== provenance.imageId ||
    labels[SOURCE_LABEL] !== provenance.sourceFingerprint
  ) {
    return { status: "invalid", reason: "image mismatch" };
  }
  const results = report.Results;
  if (results !== undefined && !Array.isArray(results)) {
    return { status: "invalid", reason: "malformed report" };
  }
  const vulnerabilities = [];
  for (const result of results ?? []) {
    if (!isPlainObject(result)) {
      return { status: "invalid", reason: "malformed report" };
    }
    const targetVulnerabilities = result.Vulnerabilities;
    if (targetVulnerabilities !== undefined && !Array.isArray(targetVulnerabilities)) {
      return { status: "invalid", reason: "malformed report" };
    }
    for (const vulnerability of targetVulnerabilities ?? []) {
      if (!isPlainObject(vulnerability)) {
        return { status: "invalid", reason: "malformed report" };
      }
      const id = requiredString(vulnerability.VulnerabilityID);
      const severity = requiredString(vulnerability.Severity);
      const packageName = requiredString(vulnerability.PkgName);
      const installed = requiredString(vulnerability.InstalledVersion);
      const fixed = optionalString(vulnerability, "FixedVersion");
      const status = optionalString(vulnerability, "Status");
      if (
        id === null ||
        severity === null ||
        packageName === null ||
        installed === null ||
        fixed === null ||
        status === null
      ) {
        return { status: "invalid", reason: "malformed report" };
      }
      vulnerabilities.push({
        id,
        severity,
        package: packageName,
        installed,
        fixed,
        status,
      });
    }
  }
  return {
    status: "valid",
    rowCount: vulnerabilities.length,
    projection: {
      imageRef: report.ArtifactName,
      imageId: metadata.ImageID,
      sourceFingerprint: labels[SOURCE_LABEL],
      vulnerabilities,
    },
  };
}

function takePrefix(line, prefix) {
  return line.startsWith(prefix) ? line.slice(prefix.length) : null;
}

function parsePackageResult(result, ruleId) {
  const message = result.message;
  if (!isPlainObject(message) || typeof message.text !== "string") return null;
  const lines = message.text.split("\n");
  if (lines.length < 5) return null;
  const packageName = takePrefix(lines[0], "Package: ");
  const installed = takePrefix(lines[1], "Installed Version: ");
  const id = takePrefix(lines[2], "Vulnerability ");
  const severity = takePrefix(lines[3], "Severity: ");
  const fixed = takePrefix(lines[4], "Fixed Version: ");
  if (
    packageName === null ||
    installed === null ||
    id === null ||
    severity === null ||
    fixed === null ||
    !isNonBlank(packageName) ||
    !isNonBlank(installed) ||
    !isNonBlank(id) ||
    !isNonBlank(fixed) ||
    id !== ruleId ||
    (severity !== "HIGH" && severity !== "CRITICAL")
  ) {
    return null;
  }
  return { id, severity, package: packageName, installed, fixed };
}

function parseGateReport(text, provenance) {
  const parsed = parseJson(text);
  if (!parsed.ok) return { kind: "invalid" };
  const document = parsed.value;
  if (!isPlainObject(document) || document.version !== "2.1.0") {
    return { kind: "invalid" };
  }
  if (!Array.isArray(document.runs) || document.runs.length !== 1) {
    return { kind: "invalid" };
  }
  const run = document.runs[0];
  if (!isPlainObject(run)) return { kind: "invalid" };
  const tool = run.tool;
  if (!isPlainObject(tool) || !isPlainObject(tool.driver) || tool.driver.name !== "Trivy") {
    return { kind: "invalid" };
  }
  if (!Array.isArray(run.results)) return { kind: "invalid" };
  const properties = run.properties;
  if (!isPlainObject(properties)) return { kind: "invalid" };
  const imageName = properties.imageName;
  const imageId = properties.imageID;
  if (!isNonBlank(imageName) || !isNonBlank(imageId)) return { kind: "invalid" };
  if (imageName !== provenance.imageRef || imageId !== provenance.imageId) {
    return { kind: "mismatch" };
  }
  const rules = tool.driver.rules;
  const rulesById = new Map();
  if (rules !== undefined) {
    if (!Array.isArray(rules)) return { kind: "invalid" };
    for (const rule of rules) {
      if (!isPlainObject(rule)) return { kind: "invalid" };
      const id = rule.id;
      const name = rule.name;
      if (!isNonBlank(id) || !isNonBlank(name)) return { kind: "invalid" };
      const previous = rulesById.get(id);
      if (previous !== undefined && previous !== name) return { kind: "invalid" };
      rulesById.set(id, name);
    }
  }
  const vulnerabilities = [];
  let otherFindingCount = 0;
  for (const result of run.results) {
    if (!isPlainObject(result)) return { kind: "invalid" };
    const ruleId = result.ruleId;
    if (!isNonBlank(ruleId)) return { kind: "invalid" };
    const ruleName = rulesById.get(ruleId);
    if (ruleName === undefined) return { kind: "invalid" };
    if (ruleName === RULE_OS_PACKAGE || ruleName === RULE_LANGUAGE_PACKAGE) {
      const row = parsePackageResult(result, ruleId);
      if (row === null) return { kind: "invalid" };
      vulnerabilities.push(row);
    } else if (OTHER_RULE_NAMES.has(ruleName)) {
      otherFindingCount += 1;
    } else {
      return { kind: "invalid" };
    }
  }
  return {
    kind: "valid",
    imageRef: imageName,
    imageId,
    vulnerabilities,
    otherFindingCount,
  };
}

function evaluateGate(gateOutcome, gatePath, provenance) {
  if (!provenance.verified) {
    return { kind: "unavailable" };
  }
  if (gateOutcome !== "success" && gateOutcome !== "failure") {
    return { kind: "error", didNotRun: true };
  }
  const read = readUtf8(gatePath);
  if (!read.ok) return { kind: "error", didNotRun: false, reason: REASON_UNREADABLE };
  const parsed = parseGateReport(read.text, provenance);
  if (parsed.kind === "invalid") {
    return { kind: "error", didNotRun: false, reason: REASON_INVALID };
  }
  if (parsed.kind === "mismatch") {
    return { kind: "error", didNotRun: false, reason: REASON_IMAGE_MISMATCH };
  }
  const hasResults = parsed.vulnerabilities.length + parsed.otherFindingCount > 0;
  if (gateOutcome === "success" && !hasResults) {
    return { ...parsed, kind: "passed" };
  }
  if (gateOutcome === "failure" && hasResults) {
    return { ...parsed, kind: "blocking" };
  }
  return { kind: "error", didNotRun: false, reason: REASON_DISAGREE };
}

function determinePrimary(provenance, steps, gate) {
  for (const step of steps.slice(0, 4)) {
    if (step.outcome !== "success") return { kind: "prereq", step };
  }
  if (!provenance.verified) {
    return { kind: "provenance", reason: provenance.reason };
  }
  if (gate.kind === "passed" || gate.kind === "blocking") {
    return { kind: gate.kind };
  }
  return { kind: "gate", gate };
}

function persistProjection(filePath, evidence) {
  if (evidence.status !== "valid") {
    // No validated projection will be written, so any pre-existing file at the
    // destination is stale and must not remain selectable by the fixed upload paths.
    discardEvidence(filePath);
    return true;
  }
  if (writeJson(filePath, evidence.projection)) return true;
  evidence.status = "unavailable";
  evidence.reason = "safe evidence could not be written";
  evidence.projection = null;
  return false;
}

function buildGateEvidence(gate, gateOutcome) {
  return {
    imageRef: gate.imageRef,
    imageId: gate.imageId,
    gateOutcome,
    vulnerabilities: gate.vulnerabilities,
    otherFindingCount: gate.otherFindingCount,
  };
}

function formatEvidenceStatus(evidence) {
  if (evidence.status === "valid") {
    return `\`valid\` (${evidence.rowCount} rows)`;
  }
  return `\`${evidence.status}\` (${evidence.reason})`;
}

function appendBlockingRows(lines, gate, gatePersisted, uploadWithheld) {
  const vulnerabilities = gate.vulnerabilities;
  if (vulnerabilities.length === 0) return;
  const sorted = [...vulnerabilities].sort(compareVulnerabilities);
  const shown = sorted.slice(0, MAX_RENDERED_ROWS);
  lines.push("");
  lines.push("| ID | Severity | Package | Installed | Fixed |");
  lines.push("| --- | --- | --- | --- | --- |");
  for (const row of shown) {
    lines.push(
      `| ${renderValue(row.id)} | ${renderValue(row.severity)} | ${renderValue(
        row.package,
      )} | ${renderValue(row.installed)} | ${renderValue(row.fixed)} |`,
    );
  }
  let destination = "Complete normalized rows could not be staged safely.";
  if (gatePersisted) {
    destination = uploadWithheld
      ? "Complete normalized rows are in `gate-evidence.json`, but the evidence upload is withheld."
      : "Complete normalized rows are in `gate-evidence.json` in the uploaded evidence artifact.";
  }
  lines.push("");
  lines.push(
    `Displayed ${shown.length} of ${vulnerabilities.length} rows; omitted ${
      vulnerabilities.length - shown.length
    }. ${destination}`,
  );
}

function appendOtherFindings(lines, count, gatePersisted, uploadWithheld) {
  const reference =
    gatePersisted && !uploadWithheld
      ? "; see `gate-evidence.json` in the uploaded evidence artifact"
      : "";
  lines.push(`Other findings: ${count}${reference}`);
}

function appendClassification(
  lines,
  primary,
  gate,
  gateOutcome,
  reportingErrors,
  gatePersisted,
  stagingError,
  uploadWithheld,
) {
  if (primary.kind === "prereq") {
    const label = renderValue(primary.step.label);
    const outcome = renderValue(displayOutcome(primary.step.outcome));
    lines.push(
      `**${CLASS_ERROR}** at \`${label}\` (outcome \`${outcome}\`): the gate did not complete verification.`,
    );
    return;
  }
  if (primary.kind === "provenance") {
    lines.push(
      `**${CLASS_ERROR}** at \`${STEP_PROVENANCE}\`: \`${primary.reason}\`. The gate did not complete verification.`,
    );
    return;
  }
  if (primary.kind === "gate") {
    const outcome = renderValue(displayOutcome(gateOutcome));
    if (primary.gate.didNotRun || !primary.gate.reason) {
      lines.push(
        `**${CLASS_ERROR}** at \`${STEP_GATE}\` (outcome \`${outcome}\`): the gate did not complete verification.`,
      );
    } else {
      lines.push(
        `**${CLASS_ERROR}** at \`${STEP_GATE}\` (outcome \`${outcome}\`): \`${primary.gate.reason}\`.`,
      );
    }
    lines.push("");
    lines.push("No gate rows are inferred.");
    return;
  }
  if (primary.kind === "passed") {
    if (stagingError) {
      // A summary that could not be staged is not a verdict. Report the
      // verified native result as diagnostic evidence without a clean headline.
      lines.push(
        `**${CLASS_ERROR}**: the native gate reported no blocking findings, but the safe summary could not be staged to \`summary.md\`; the evidence upload is withheld, so this is not a clean or complete verdict.`,
      );
      return;
    }
    if (reportingErrors) {
      lines.push(
        `**${CLASS_ERROR}**: safe supporting or gate evidence was unavailable or invalid; the verified native gate had no blocking findings, but this summary is not a clean claim.`,
      );
      return;
    }
    lines.push(`**${CLASS_PASSED}**`);
    lines.push("");
    appendOtherFindings(lines, gate.otherFindingCount, gatePersisted, uploadWithheld);
    return;
  }
  lines.push(`**${CLASS_BLOCKING}**`);
  appendBlockingRows(lines, gate, gatePersisted, uploadWithheld);
  lines.push("");
  appendOtherFindings(lines, gate.otherFindingCount, gatePersisted, uploadWithheld);
}

function buildSummary(context) {
  const {
    environment,
    steps,
    provenance,
    supportingAll,
    supportingFixable,
    gate,
    gatePersisted,
    primary,
    gateWriteError,
    stagingError,
  } = context;
  const lines = [SUMMARY_HEADING, ""];

  const selectedImage =
    environment.imageRef === "" ? "not provided" : renderValue(environment.imageRef);
  lines.push(`- Selected local image: \`${selectedImage}\``);
  if (provenance.verified) {
    lines.push(`- Image ID: \`${renderValue(provenance.imageId)}\``);
  } else {
    lines.push("- Image ID: not verified");
  }
  lines.push(
    `- Evidence artifact: \`keycloak-image-scan-${renderValue(
      artifactSha(environment.githubSha),
    )}\``,
  );
  lines.push(
    "- Availability: check the `Upload Keycloak image scan evidence` step in this run for the uploaded evidence artifact.",
  );
  lines.push("");
  lines.push("| Step | Outcome |");
  lines.push("| --- | --- |");
  for (const step of steps) {
    lines.push(
      `| \`${renderValue(step.label)}\` | \`${renderValue(displayOutcome(step.outcome))}\` |`,
    );
  }
  const supportingError = supportingAll.status !== "valid" || supportingFixable.status !== "valid";
  const reportingErrors = supportingError || gateWriteError;
  const uploadWithheld = stagingError === true || gateWriteError || evidenceCleanupFailed;
  lines.push("");
  appendClassification(
    lines,
    primary,
    gate,
    steps[4].outcome,
    reportingErrors,
    gatePersisted,
    stagingError === true,
    uploadWithheld,
  );
  lines.push("");
  lines.push("**Supporting evidence**");
  lines.push(`- \`${STEP_ALL}\`: ${formatEvidenceStatus(supportingAll)}`);
  lines.push(`- \`${STEP_FIXABLE}\`: ${formatEvidenceStatus(supportingFixable)}`);
  if (gate.kind === "passed" || gate.kind === "blocking") {
    lines.push(
      gatePersisted
        ? "- Native gate evidence: `valid`"
        : "- Native gate evidence: `unavailable` (safe evidence could not be written)",
    );
  }
  if ((supportingError || gateWriteError) && primary.kind === "blocking") {
    lines.push("");
    lines.push(
      "**Reporting error**: supporting or gate evidence was unavailable or invalid; the evidence artifact is incomplete, so this is not a complete scan record.",
    );
  }
  if (stagingError && primary.kind !== "passed") {
    lines.push("");
    lines.push(
      "**Scanner or report error**: the safe summary could not be staged to `summary.md`; verified findings above remain visible, the evidence upload is withheld, and this is not a clean or complete verdict.",
    );
  }
  return `${lines.join("\n")}\n`;
}

function readEnvironment() {
  return {
    cwd: process.cwd(),
    runnerTemp: process.env.RUNNER_TEMP || null,
    githubStepSummary: process.env.GITHUB_STEP_SUMMARY || null,
    githubOutput: process.env.GITHUB_OUTPUT || null,
    githubSha: process.env.GITHUB_SHA ?? "",
    githubRunId: process.env.GITHUB_RUN_ID ?? "",
    githubRunAttempt: process.env.GITHUB_RUN_ATTEMPT ?? "",
    imageRef: process.env.KEYCLOAK_IMAGE_REF ?? "",
    imageId: process.env.KEYCLOAK_IMAGE_ID ?? "",
    provenanceOutcome: process.env.KEYCLOAK_PROVENANCE_OUTCOME ?? "",
    allOutcome: process.env.KEYCLOAK_ALL_OUTCOME ?? "",
    fixableOutcome: process.env.KEYCLOAK_FIXABLE_OUTCOME ?? "",
    recheckOutcome: process.env.KEYCLOAK_RECHECK_OUTCOME ?? "",
    gateOutcome: process.env.KEYCLOAK_GATE_OUTCOME ?? "",
  };
}

function stageSummary(evidenceDirectory, summaryText) {
  if (!isRealDirectory(evidenceDirectory)) return false;
  return writeExclusiveUtf8(path.join(evidenceDirectory, "summary.md"), summaryText);
}

function appendJobSummary(summaryPath, summaryText) {
  if (!summaryPath) return false;
  try {
    appendFileSync(summaryPath, summaryText, { encoding: "utf8" });
    return true;
  } catch {
    return false;
  }
}

function run() {
  const environment = readEnvironment();
  const trivyDirectory = environment.runnerTemp
    ? path.join(environment.runnerTemp, "teck-keycloak-trivy")
    : null;
  const evidenceDirectory = environment.runnerTemp
    ? path.join(environment.runnerTemp, "teck-keycloak-evidence")
    : null;
  const trivyReady = isRealDirectory(trivyDirectory);
  const evidenceReady = isRealDirectory(evidenceDirectory);

  const steps = [
    { label: STEP_PROVENANCE, outcome: environment.provenanceOutcome },
    { label: STEP_ALL, outcome: environment.allOutcome },
    { label: STEP_FIXABLE, outcome: environment.fixableOutcome },
    { label: STEP_RECHECK, outcome: environment.recheckOutcome },
    { label: STEP_GATE, outcome: environment.gateOutcome },
  ];

  const firstFailedStep = steps.slice(0, 4).find((step) => step.outcome !== "success") ?? null;
  const provenance =
    steps[0].outcome === "success"
      ? loadProvenance(environment)
      : { verified: false, reason: "step did not succeed" };
  const supportingAll = projectSupportingReport(
    trivyReady ? path.join(trivyDirectory, "all.json") : null,
    steps[1].outcome,
    provenance,
  );
  const supportingFixable = projectSupportingReport(
    trivyReady ? path.join(trivyDirectory, "fixable.json") : null,
    steps[2].outcome,
    provenance,
  );
  const gate =
    firstFailedStep !== null || !provenance.verified
      ? { kind: "unavailable" }
      : evaluateGate(
          steps[4].outcome,
          trivyReady ? path.join(trivyDirectory, "gate.sarif") : null,
          provenance,
        );

  if (evidenceReady) {
    persistProjection(path.join(evidenceDirectory, "all-vulnerabilities.json"), supportingAll);
    persistProjection(
      path.join(evidenceDirectory, "fixable-vulnerabilities.json"),
      supportingFixable,
    );
  } else {
    for (const evidence of [supportingAll, supportingFixable]) {
      if (evidence.status === "valid") {
        evidence.status = "unavailable";
        evidence.reason = "safe evidence could not be written";
        evidence.projection = null;
      }
    }
  }

  let gatePersisted = true;
  let gateWriteError = false;
  if (gate.kind === "passed" || gate.kind === "blocking") {
    gatePersisted = writeJson(
      evidenceReady ? path.join(evidenceDirectory, "gate-evidence.json") : null,
      buildGateEvidence(gate, steps[4].outcome),
    );
    gateWriteError = !gatePersisted;
  } else if (evidenceReady) {
    // No gate projection belongs to this invocation, so any file at the fixed
    // destination must not remain selectable by the evidence upload paths.
    discardEvidence(path.join(evidenceDirectory, "gate-evidence.json"));
  }

  const primary = determinePrimary(provenance, steps, gate);
  const supportingError = supportingAll.status !== "valid" || supportingFixable.status !== "valid";
  let failed =
    (primary.kind !== "passed" && primary.kind !== "blocking") || supportingError || gateWriteError;

  const summaryContext = {
    environment,
    steps,
    provenance,
    supportingAll,
    supportingFixable,
    gate,
    gatePersisted,
    primary,
    gateWriteError,
  };
  const summaryText = buildSummary(summaryContext);

  // Finalize staging before the Actions classification. A staging failure must
  // not leave a clean verdict visible, and a later job-summary failure must not
  // leave a staged clean summary available to the fixed artifact paths.
  let summaryStaged = stageSummary(evidenceDirectory, summaryText);
  let summaryOutput = summaryText;
  if (!summaryStaged) {
    reportSafe("Keycloak image scan summary could not be staged.");
    summaryOutput = buildSummary({ ...summaryContext, stagingError: true });
    failed = true;
  }

  if (!appendJobSummary(environment.githubStepSummary, summaryOutput)) {
    reportSafe("Keycloak image scan summary could not be appended to the job summary.");
    if (summaryStaged) {
      discardEvidence(evidenceReady ? path.join(evidenceDirectory, "summary.md") : null);
      summaryStaged = false;
    }

    failed = true;
  }

  // A validated native blocker must remain publishable even when a supporting
  // projection made this reporting step fail. The upload condition accepts this
  // marker in addition to a successful reporting step; invalid or unwritable
  // projections are never retained, so the dedicated artifact contains only
  // validated safe files and the staged summary explicitly records the
  // incomplete evidence set.
  const blockingEvidence =
    primary.kind === "blocking" && gatePersisted && summaryStaged && !evidenceCleanupFailed;
  if (
    environment.githubOutput &&
    !writeStepOutput(
      environment.githubOutput,
      "blocking_evidence",
      blockingEvidence ? "true" : "false",
    )
  ) {
    reportSafe("Keycloak image scan upload eligibility could not be recorded.");
  }

  return failed ? 1 : 0;
}

function main() {
  try {
    return run();
  } catch {
    reportSafe("Keycloak image scan reporting failed safely.");
    return 1;
  }
}

process.exitCode = main();
