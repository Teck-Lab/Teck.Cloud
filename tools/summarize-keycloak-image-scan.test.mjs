import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { parse as parseYaml } from "yaml";

// Deterministic K6 coverage for the reporting CLI and its two artifact upload
// boundaries. The fixtures use real Trivy JSON/SARIF shapes so a parser that
// relies on incidental fields or array positions fails here.
const cli = fileURLToPath(new URL("./summarize-keycloak-image-scan.mjs", import.meta.url));
const workflowFile = fileURLToPath(new URL("../.github/workflows/ci.yml", import.meta.url));

const imageRef = "localhost/teck/keycloak:26.8.2-theme-local";
const otherImages = [
  "localhost/teck/other:latest",
  `localhost/teck/other@sha256:${"9".repeat(64)}`,
];
const imageId = `sha256:${"a".repeat(64)}`;
const otherImageId = `sha256:${"f".repeat(64)}`;
const sourceFingerprint = "b".repeat(64);
const checkoutSha = "c".repeat(40);
const parentSha = "d".repeat(40);
const mergeParentSha = "e".repeat(40);
const baseImageDigest = "1".repeat(64);
const baseImage = `quay.io/keycloak/keycloak:26.8.2-4@sha256:${baseImageDigest}`;
const runId = "47923780826";
const runAttempt = "1";
const marker = "TECK_KEYCLOAK_K6_SYNTHETIC_MARKER_4f917c";

const stepLabels = [
  "Verify Keycloak image provenance",
  "Record all Keycloak image vulnerabilities",
  "Record fixable Keycloak image vulnerabilities",
  "Recheck Keycloak image identity before the native gate",
  "Gate fixable Keycloak image vulnerabilities",
];
const outputNames = [
  "all-vulnerabilities.json",
  "fixable-vulnerabilities.json",
  "gate-evidence.json",
  "summary.md",
];
const rawNames = ["all.json", "fixable.json", "gate.sarif"];
const absent = Symbol("absent");

function sourceVulnerability(overrides = {}) {
  return {
    VulnerabilityID: "CVE-2026-119373",
    VendorIDs: ["RHSA-2026:119373"],
    PkgID: "sqlite-libs-3.34.1-11.el9_8.x86_64",
    PkgName: "sqlite-libs",
    PkgIdentifier: {
      PURL: "pkg:rpm/redhat/sqlite-libs@3.34.1-11.el9_8?arch=x86_64",
      UID: marker,
    },
    InstalledVersion: "3.34.1-11.el9_8",
    FixedVersion: "3.34.1-12.el9_9",
    Status: "fixed",
    Layer: { DiffID: `sha256:${"2".repeat(64)}` },
    SeveritySource: "redhat",
    PrimaryURL: "https://access.redhat.com/security/cve/CVE-2026-119373",
    DataSource: {
      ID: "redhat",
      Name: "Red Hat CVE Database",
      URL: "https://access.redhat.com/security/cve",
    },
    Title: `${marker} title`,
    Description: `${marker} description`,
    Severity: "HIGH",
    CweIDs: ["CWE-89"],
    CVSS: {
      redhat: {
        V3Vector: "CVSS:3.1/AV:N/AC:L/PR:N/UI:N/S:U/C:H/I:H/A:H",
        V3Score: 9.8,
      },
    },
    References: [`https://example.invalid/${marker}`],
    PublishedDate: "2026-11-01T00:00:00Z",
    LastModifiedDate: "2026-11-02T00:00:00Z",
    PkgPath: `${marker}/path`,
    Match: marker,
    Code: {
      Lines: [{ Number: 1, Content: marker, IsCause: true }],
    },
    ...overrides,
  };
}

function supportingReport({
  vulnerabilities = [sourceVulnerability()],
  includeMarker = true,
} = {}) {
  const marked = includeMarker ? marker : "ordinary";
  return {
    SchemaVersion: 2,
    CreatedAt: "2026-12-07T09:00:00.000000+00:00",
    ArtifactName: imageRef,
    ArtifactType: "container_image",
    Metadata: {
      OS: { Family: "redhat", Name: "9.9" },
      ImageID: imageId,
      DiffIDs: [`sha256:${"3".repeat(64)}`, `sha256:${"4".repeat(64)}`],
      RepoTags: [imageRef],
      RepoDigests: [
        `${imageRef.split(":")[0]}@sha256:${"5".repeat(64)}`,
        `${marked}@sha256:${"6".repeat(64)}`,
      ],
      ImageConfig: {
        architecture: "amd64",
        created: "2026-11-20T00:00:00Z",
        history: [
          {
            created: "2026-11-20T00:00:00Z",
            created_by: `/bin/sh -c #(nop) ${marked}`,
            comment: marked,
          },
        ],
        os: "linux",
        rootfs: { type: "layers", diff_ids: [`sha256:${"7".repeat(64)}`] },
        config: {
          Env: [`KEYCLOAK_ADMIN=${marked}`],
          Cmd: ["/opt/keycloak/bin/kc.sh", "start", "--optimized"],
          Labels: {
            "org.teck.cloud.source-sha256": sourceFingerprint,
            "org.opencontainers.image.title": marked,
          },
        },
      },
    },
    Results: [
      {
        Target: `${imageRef} (redhat 9.9)`,
        Class: "os-pkgs",
        Type: "redhat",
        Vulnerabilities: vulnerabilities,
        Secrets: includeMarker
          ? [
              {
                RuleID: "aws-access-key-id",
                Category: "AWS",
                Severity: "CRITICAL",
                Title: `${marked} secret`,
                StartLine: 1,
                EndLine: 1,
                Match: marked,
                Code: {
                  Lines: [{ Number: 1, Content: marked, IsCause: true }],
                },
              },
            ]
          : [],
        Misconfigurations: includeMarker
          ? [
              {
                Type: "Dockerfile",
                ID: "DS002",
                Title: `${marked} misconfiguration`,
                Description: marked,
                Severity: "HIGH",
                Message: marked,
                CauseMetadata: { StartLine: 1, EndLine: 1, Code: marked },
              },
            ]
          : [],
      },
    ],
  };
}

function provenance(overrides = {}) {
  return {
    checkout: checkoutSha,
    parents: `${checkoutSha} ${parentSha} ${mergeParentSha}`,
    imageRef,
    imageId,
    baseImage,
    sourceFingerprint,
    runId,
    runAttempt,
    ...overrides,
  };
}

function trivyRule(id, name = "OsPackageVulnerability") {
  return {
    id,
    name,
    shortDescription: { text: `${marker} short description` },
    fullDescription: { text: `${marker} full description` },
    help: {
      text: `Vulnerability ${id}\nSeverity: HIGH\nPackage: x\nFixed Version: y\nLink: [x](y)\n${marker}`,
      markdown: `**${marker}**`,
    },
    defaultConfiguration: { level: "error" },
    properties: {
      tags: ["security", "vulnerability", id],
      "problem.severity": "error",
      secret: marker,
    },
    helpUri: `https://avd.aquasec.com/nvd/${id}`,
  };
}

function packageResult(id, overrides = {}) {
  const packageName = overrides.packageName ?? "sqlite-libs";
  const installed = overrides.installed ?? "3.34.1-11.el9_8";
  const fixed = overrides.fixed ?? "3.34.1-12.el9_9";
  const severity = overrides.severity ?? "HIGH";
  const messageId = overrides.messageId ?? id;
  return {
    ruleId: id,
    ruleIndex: overrides.ruleIndex ?? 0,
    level: "error",
    message: {
      text: [
        `Package: ${packageName}`,
        `Installed Version: ${installed}`,
        `Vulnerability ${messageId}`,
        `Severity: ${severity}`,
        `Fixed Version: ${fixed}`,
        `Link: [${id}](https://avd.aquasec.com/nvd/${id}?${marker})`,
        `${marker} description after the fixed fields`,
      ].join("\n"),
    },
    locations: [
      {
        physicalLocation: {
          artifactLocation: { uri: `file:///var/lib/rpm/${marker}` },
          region: {
            startLine: 1,
            startColumn: 1,
            endLine: 1,
            endColumn: 2,
            snippet: { text: marker },
          },
        },
      },
    ],
    properties: { secret: marker },
  };
}

function otherResult(ruleId, ruleName, overrides = {}) {
  return {
    ruleId,
    ruleIndex: overrides.ruleIndex ?? 0,
    level: "error",
    message: {
      text: [
        `Artifact: ${imageRef}`,
        `Type: ${ruleName}`,
        `Secret ${marker}`,
        `Severity: HIGH`,
        `Match: ${marker}`,
      ].join("\n"),
    },
    locations: [
      {
        physicalLocation: {
          artifactLocation: { uri: `file:///etc/${marker}` },
          region: {
            startLine: overrides.startLine ?? 1,
            startColumn: 1,
            endLine: 1,
            endColumn: 2,
            snippet: { text: marker },
          },
        },
      },
    ],
    properties: { secret: marker },
  };
}

function sarifReport({
  results = [],
  rules = undefined,
  imageName = imageRef,
  imageID = imageId,
  version = "2.1.0",
  driverName = "Trivy",
  runs = undefined,
  driver = undefined,
  runProperties = undefined,
} = {}) {
  const derivedRules = [];
  if (rules === undefined) {
    for (const result of results) {
      if (!derivedRules.some((rule) => rule.id === result.ruleId)) {
        derivedRules.push(trivyRule(result.ruleId));
      }
    }
  }
  const defaultDriver = {
    fullName: "Trivy Vulnerability Scanner",
    informationUri: "https://github.com/aquasecurity/trivy",
    name: driverName,
    version: "0.76.2",
    rules: rules ?? derivedRules,
    properties: { secret: marker },
  };
  const properties = {
    imageName,
    repoTags: [imageRef],
    repoDigests: [`${imageRef}@sha256:${baseImageDigest}`, `${marker}@sha256:${"8".repeat(64)}`],
    imageID,
    secret: marker,
    ...runProperties,
  };
  const run = {
    tool: { driver: driver ?? defaultDriver },
    properties,
    results,
    columnKind: "utf16CodeUnits",
    invocations: [
      {
        executionSuccessful: true,
        toolExecutionNotifications: [{ message: { text: `${marker} notification` } }],
      },
    ],
  };
  return {
    $schema: "https://json.schemastore.org/sarif-2.1.0.json",
    version,
    runs: runs ?? [run],
    properties: { secret: marker },
  };
}

function writeInput(fixture, key, value) {
  if (value === absent) return;
  const file = fixture.files[key];
  fs.writeFileSync(file, typeof value === "string" ? value : `${JSON.stringify(value, null, 2)}\n`);
}

function resolveWorkflowPath(entry, { repo, runner }) {
  const resolved = String(entry)
    .trim()
    .replace(/\$\{\{\s*github\.workspace\s*\}\}/gu, repo)
    .replace(/\$\{\{\s*runner\.temp\s*\}\}/gu, runner)
    .replace(/\$\{\{\s*github\.sha\s*\}\}/gu, checkoutSha);
  return path.isAbsolute(resolved) ? resolved : path.resolve(repo, resolved);
}

function configuredRawPaths(workflow, roots) {
  return {
    all: resolveWorkflowPath(
      workflowStep(workflow, "Record all Keycloak image vulnerabilities").with.output,
      roots,
    ),
    fixable: resolveWorkflowPath(
      workflowStep(workflow, "Record fixable Keycloak image vulnerabilities").with.output,
      roots,
    ),
    gate: resolveWorkflowPath(
      workflowStep(workflow, "Gate fixable Keycloak image vulnerabilities").with.output,
      roots,
    ),
  };
}

function configuredEvidencePaths(workflow, roots) {
  const entries = String(workflowStep(workflow, "Upload Keycloak image scan evidence").with.path)
    .split("\n")
    .map((entry) => entry.trim())
    .filter(Boolean)
    .map((entry) => resolveWorkflowPath(entry, roots));
  assert.equal(entries.length, 5, "dedicated upload must configure exactly five paths");
  return {
    provenance: entries[0],
    all: entries[1],
    fixable: entries[2],
    gate: entries[3],
    summary: entries[4],
  };
}

function makeFixture() {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "teck-keycloak-scan-k6-"));
  const repo = path.join(root, "checkout");
  const runner = path.join(root, "runner");
  const workflow = readWorkflow();
  const rawPaths = configuredRawPaths(workflow, { repo, runner });
  const evidencePaths = configuredEvidencePaths(workflow, { repo, runner });
  const rawDirectory = path.dirname(rawPaths.all);
  const evidenceDirectory = path.dirname(evidencePaths.all);
  fs.mkdirSync(path.dirname(evidencePaths.provenance), { recursive: true });
  fs.mkdirSync(rawDirectory, { recursive: true, mode: 0o700 });
  fs.mkdirSync(evidenceDirectory, { recursive: true, mode: 0o700 });
  const stepSummary = path.join(runner, "step-summary.md");
  const stepOutput = path.join(runner, "step-output");
  return {
    root,
    repo,
    runner,
    rawDirectory,
    evidenceDirectory,
    stepSummary,
    stepOutput,
    configured: { raw: rawPaths, evidence: evidencePaths },
    files: {
      all: rawPaths.all,
      fixable: rawPaths.fixable,
      gate: rawPaths.gate,
      provenance: evidencePaths.provenance,
    },
  };
}

function snapshotFiles(directory) {
  const snapshot = new Map();
  if (!fs.existsSync(directory)) return snapshot;
  for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    if (!entry.isFile()) continue;
    const file = path.join(directory, entry.name);
    snapshot.set(entry.name, fs.readFileSync(file));
  }
  return snapshot;
}

function executeCase(options = {}) {
  const fixture = makeFixture();
  const values = {
    all: options.all === undefined ? supportingReport() : options.all,
    fixable: options.fixable === undefined ? supportingReport() : options.fixable,
    gate: options.gate === undefined ? sarifReport() : options.gate,
    provenance: options.provenance === undefined ? provenance() : options.provenance,
  };
  for (const [key, value] of Object.entries(values)) writeInput(fixture, key, value);
  if (options.beforeRun) options.beforeRun(fixture);

  const rawSnapshot = snapshotFiles(fixture.rawDirectory);
  const provenanceSnapshot = fs.existsSync(fixture.files.provenance)
    ? fs.readFileSync(fixture.files.provenance)
    : null;
  const environment = {
    ...process.env,
    RUNNER_TEMP: fixture.runner,
    GITHUB_STEP_SUMMARY: fixture.stepSummary,
    GITHUB_OUTPUT: fixture.stepOutput,
    GITHUB_SHA: checkoutSha,
    GITHUB_RUN_ID: runId,
    GITHUB_RUN_ATTEMPT: runAttempt,
    KEYCLOAK_IMAGE_REF: imageRef,
    KEYCLOAK_IMAGE_ID: imageId,
    KEYCLOAK_PROVENANCE_OUTCOME: "success",
    KEYCLOAK_ALL_OUTCOME: "success",
    KEYCLOAK_FIXABLE_OUTCOME: "success",
    KEYCLOAK_RECHECK_OUTCOME: "success",
    KEYCLOAK_GATE_OUTCOME: options.gateOutcome ?? "success",
    ...(options.env ?? {}),
  };
  delete environment.GITHUB_WORKSPACE;
  for (const [key, value] of Object.entries(options.env ?? {})) {
    if (value === undefined) delete environment[key];
  }

  const processResult = spawnSync(process.execPath, [cli], {
    cwd: fixture.repo,
    env: environment,
    encoding: "utf8",
    timeout: 30_000,
  });

  const evidence = {};
  for (const name of outputNames) {
    const file = path.join(fixture.evidenceDirectory, name);
    try {
      evidence[name] = fs.readFileSync(file, "utf8");
    } catch {
      evidence[name] = undefined;
    }
  }
  const stepSummary = fs.existsSync(fixture.stepSummary)
    ? fs.readFileSync(fixture.stepSummary, "utf8")
    : undefined;
  const stepOutput = fs.existsSync(fixture.stepOutput)
    ? fs.readFileSync(fixture.stepOutput, "utf8")
    : undefined;
  const outputs = {};
  for (const line of (stepOutput ?? "").split("\n")) {
    const separator = line.indexOf("=");
    if (separator > 0) outputs[line.slice(0, separator)] = line.slice(separator + 1);
  }

  const snapshotAfter = snapshotFiles(fixture.rawDirectory);
  const sameFileSet =
    [...rawSnapshot.keys()].sort().join("\n") === [...snapshotAfter.keys()].sort().join("\n");
  const rawInputsUnchanged =
    sameFileSet &&
    [...rawSnapshot].every(([name, bytes]) => Buffer.compare(snapshotAfter.get(name), bytes) === 0);
  const provenanceUnchanged =
    provenanceSnapshot === null
      ? !fs.existsSync(fixture.files.provenance)
      : Buffer.compare(provenanceSnapshot, fs.readFileSync(fixture.files.provenance)) === 0;

  return {
    fixture,
    status: processResult.status,
    signal: processResult.signal,
    stdout: processResult.stdout,
    stderr: processResult.stderr,
    evidence,
    summary: evidence["summary.md"],
    stepSummary,
    stepOutput,
    outputs,
    rawInputsUnchanged,
    provenanceUnchanged,
    parsed(name) {
      return evidence[name] === undefined ? undefined : JSON.parse(evidence[name]);
    },
  };
}

function cleanup(result) {
  fs.rmSync(result.fixture.root, { recursive: true, force: true });
}

function assertSafeOutputs(result) {
  const outputs = {
    stdout: result.stdout,
    stderr: result.stderr,
    summary: result.summary,
    stepSummary: result.stepSummary,
    stepOutput: result.stepOutput,
    ...result.evidence,
  };
  for (const [label, content] of Object.entries(outputs)) {
    if (content === undefined) continue;
    assert.ok(!content.includes(marker), `synthetic marker leaked into ${label}`);
    assert.ok(
      !content.includes("VulnerabilityID") && !content.includes("SchemaVersion"),
      `raw scanner content leaked into ${label}`,
    );
  }
  assert.equal(result.rawInputsUnchanged, true, "raw scan inputs were modified");
  assert.equal(result.provenanceUnchanged, true, "provenance input was modified");
}

function dataRows(summary) {
  return summary
    .split("\n")
    .filter((line) => {
      const cells = line.trim().split("|");
      if (cells.length < 7) return false;
      return /^CVE-/.test(cells[1].trim());
    })
    .map((line) =>
      line
        .trim()
        .split("|")
        .slice(1, -1)
        .map((cell) => cell.trim()),
    );
}

function assertStepOutcome(summary, label, outcome) {
  const start = summary.indexOf(label);
  assert.ok(start >= 0, `summary must list ${label}`);
  const following = stepLabels
    .map((candidate) => summary.indexOf(candidate))
    .filter((index) => index > start)
    .sort((left, right) => left - right);
  const end = following.length > 0 ? following[0] : summary.length;
  assert.match(
    summary.slice(start, end),
    new RegExp(`\\b${outcome}\\b`),
    `${label} must record outcome ${outcome}`,
  );
}

function assertStepOrder(summary) {
  const indexes = stepLabels.map((label) => summary.indexOf(label));
  for (const [index, label] of stepLabels.entries()) {
    assert.ok(indexes[index] >= 0, `summary must list ${label}`);
    if (index > 0) {
      assert.ok(indexes[index] > indexes[index - 1], `${label} must follow the previous step`);
    }
  }
}

function assertNoCleanClaim(summary) {
  assert.ok(!summary.includes("Passed: no blocking findings"), "must not claim a clean scan");
}

function assertNoBlockingClaim(summary) {
  assert.ok(!summary.includes("Blocking findings reported"), "must not claim blocking findings");
}

function assertErrorSummary(result, stepLabel, reasonPattern, { reportingError = false } = {}) {
  assert.match(result.summary, /### Keycloak image scan/u);
  assert.match(
    result.summary,
    reportingError ? /(?:Scanner or report error|Reporting error)/u : /Scanner or report error/u,
  );
  assert.match(result.summary, reasonPattern);
  assert.ok(result.summary.includes(stepLabel), `error must identify ${stepLabel}`);
  assertNoCleanClaim(result.summary);
}

function assertJsonKeys(value, keys) {
  assert.equal(value !== null && typeof value === "object" && !Array.isArray(value), true);
  assert.deepEqual(Object.keys(value).sort(), [...keys].sort());
}

function assertCellSafe(cell) {
  assert.ok(Array.from(cell).length <= 128, `cell exceeds 128 code points: ${cell}`);
  assert.ok(!/\p{Cc}/u.test(cell), "control character was rendered");
  const withoutEntities = cell.replace(/&#(?:x[0-9a-f]+|\d+);/giu, "");
  assert.ok(
    !/<|>|\*|_|`|\[|\]|\\|#|!|~|\{|\}|\(|\)|\$|\^|&|\|/u.test(withoutEntities),
    `unescaped markdown/html character in ${cell}`,
  );
}

function compareRows(left, right) {
  for (const key of ["id", "severity", "package", "installed", "fixed"]) {
    if (left[key] < right[key]) return -1;
    if (left[key] > right[key]) return 1;
  }
  return 0;
}

function globToRegExp(glob) {
  let expression = "^";
  let remaining = glob.replace(/^\.\//u, "");
  if (remaining.endsWith("/")) remaining += "**";
  for (let index = 0; index < remaining.length; index += 1) {
    const character = remaining[index];
    if (character === "*" && remaining[index + 1] === "*") {
      if (remaining[index + 2] === "/") {
        expression += "(?:.*/)?";
        index += 2;
      } else {
        expression += ".*";
        index += 1;
      }
    } else if (character === "*") {
      expression += "[^/]*";
    } else if (character === "?") {
      expression += "[^/]";
    } else {
      expression += character.replace(/[\\^$+?.()|[\]{}]/gu, "\\$&");
    }
  }
  expression += "$";
  return new RegExp(expression, "u");
}

function walkFiles(directory, relative = "") {
  const files = [];
  for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    const nextRelative = relative === "" ? entry.name : `${relative}/${entry.name}`;
    const nextAbsolute = path.join(directory, entry.name);
    if (entry.isDirectory()) {
      files.push(...walkFiles(nextAbsolute, nextRelative));
    } else if (entry.isFile()) {
      files.push(nextRelative);
    }
  }
  return files;
}

function isWithinRoot(root, absolute) {
  const relative = path.relative(root, absolute);
  return relative === "" || (!relative.startsWith("..") && !path.isAbsolute(relative));
}

function selectUploadFiles(step, { repo, runner, includeHidden }) {
  const rawPaths = step?.with?.path;
  const entries = (Array.isArray(rawPaths) ? rawPaths : String(rawPaths ?? "").split("\n"))
    .map((entry) => entry.trim())
    .filter(Boolean);
  const roots = [
    { root: repo, repoRelative: true },
    { root: runner, repoRelative: false },
  ];
  const represented = [];
  for (const entry of entries) {
    const resolved = entry
      .replace(/\$\{\{\s*github\.workspace\s*\}\}/gu, repo)
      .replace(/\$\{\{\s*runner\.temp\s*\}\}/gu, runner)
      .replace(/\$\{\{\s*github\.sha\s*\}\}/gu, checkoutSha);
    const absolute = path.isAbsolute(resolved) ? resolved : path.resolve(repo, resolved);
    const owner = roots.find((candidate) => isWithinRoot(candidate.root, absolute));
    if (resolved.includes("*") || resolved.includes("?")) {
      if (!owner) continue;
      const relativePattern = path.relative(owner.root, absolute).split(path.sep).join("/");
      const pattern = globToRegExp(
        resolved.endsWith("/") ? `${relativePattern}/` : relativePattern,
      );
      for (const relative of walkFiles(owner.root)) {
        if (
          (includeHidden || !relative.split("/").some((segment) => segment.startsWith("."))) &&
          pattern.test(relative)
        ) {
          represented.push(owner.repoRelative ? relative : path.join(owner.root, relative));
        }
      }
      continue;
    }
    if (!fs.existsSync(absolute)) continue;
    if (fs.statSync(absolute).isDirectory()) {
      for (const relative of walkFiles(absolute)) {
        const file = path.join(absolute, relative);
        const hiddenRelative = owner
          ? path.relative(owner.root, file).split(path.sep).join("/")
          : relative;
        if (
          !includeHidden &&
          hiddenRelative.split("/").some((segment) => segment.startsWith("."))
        ) {
          continue;
        }
        represented.push(isWithinRoot(repo, file) ? path.relative(repo, file) : file);
      }
    } else {
      represented.push(isWithinRoot(repo, absolute) ? path.relative(repo, absolute) : absolute);
    }
  }
  return [...new Set(represented)].sort();
}

function readWorkflow() {
  return parseYaml(fs.readFileSync(workflowFile, "utf8"));
}

function workflowStep(workflow, name, job = "identity") {
  const steps = workflow?.jobs?.[job]?.steps;
  assert.ok(Array.isArray(steps), `${job} job must contain steps`);
  const step = steps.find((candidate) => candidate.name === name);
  assert.ok(step, `workflow must contain step ${name}`);
  return step;
}

test("K6 clean scan exports exact allowlisted projections and a safe summary", () => {
  const allVulnerability = sourceVulnerability();
  const unfixed = sourceVulnerability({
    VulnerabilityID: "CVE-2026-91403",
    FixedVersion: undefined,
    Status: undefined,
    Severity: "CRITICAL",
    PkgName: "sqlite-libs",
  });
  const duplicate = sourceVulnerability();
  const allReport = supportingReport({ vulnerabilities: [allVulnerability, unfixed, duplicate] });
  const fixableReport = supportingReport({ vulnerabilities: [allVulnerability, duplicate] });
  const result = executeCase({
    all: allReport,
    fixable: fixableReport,
    gate: sarifReport({ results: [] }),
  });
  try {
    assert.equal(result.status, 0, result.stderr);
    const summary = result.summary;
    assert.ok(summary.startsWith("### Keycloak image scan\n"), "missing exact heading");
    assert.ok(summary.includes(imageRef), "summary must name the selected image");
    assert.ok(summary.includes(imageId), "summary must name the verified image ID");
    assert.ok(summary.includes(`keycloak-image-scan-${checkoutSha}`), "missing artifact name");
    assert.match(
      summary,
      /Upload Keycloak image scan evidence[^\n]*(?:availability|available|artifact)/iu,
    );
    assertStepOrder(summary);
    for (const label of stepLabels) assertStepOutcome(summary, label, "success");
    assert.ok(summary.includes("Passed: no blocking findings"));
    assert.equal(dataRows(summary).length, 0);
    assert.equal(result.stepSummary, summary, "step summary must contain the same text");
    assert.equal(result.outputs.blocking_evidence, "false");
    assertSafeOutputs(result);

    const all = result.parsed("all-vulnerabilities.json");
    assertJsonKeys(all, ["imageRef", "imageId", "sourceFingerprint", "vulnerabilities"]);
    assert.deepEqual(all, {
      imageRef,
      imageId,
      sourceFingerprint,
      vulnerabilities: [
        {
          id: "CVE-2026-119373",
          severity: "HIGH",
          package: "sqlite-libs",
          installed: "3.34.1-11.el9_8",
          fixed: "3.34.1-12.el9_9",
          status: "fixed",
        },
        {
          id: "CVE-2026-91403",
          severity: "CRITICAL",
          package: "sqlite-libs",
          installed: "3.34.1-11.el9_8",
          fixed: "",
          status: "",
        },
        {
          id: "CVE-2026-119373",
          severity: "HIGH",
          package: "sqlite-libs",
          installed: "3.34.1-11.el9_8",
          fixed: "3.34.1-12.el9_9",
          status: "fixed",
        },
      ],
    });
    const fixable = result.parsed("fixable-vulnerabilities.json");
    assertJsonKeys(fixable, ["imageRef", "imageId", "sourceFingerprint", "vulnerabilities"]);
    assert.equal(
      fixable.vulnerabilities.length,
      2,
      "duplicate occurrences must not be deduplicated",
    );
    assert.deepEqual(result.parsed("gate-evidence.json"), {
      imageRef,
      imageId,
      gateOutcome: "success",
      vulnerabilities: [],
      otherFindingCount: 0,
    });
    assert.deepEqual(Object.keys(result.parsed("gate-evidence.json")), [
      "imageRef",
      "imageId",
      "gateOutcome",
      "vulnerabilities",
      "otherFindingCount",
    ]);
  } finally {
    cleanup(result);
  }
});

test("K6 blocking scan renders sorted escaped bounded rows and counts other findings", () => {
  const packageRows = [
    {
      id: "CVE-2026-0003",
      severity: "HIGH",
      packageName: "openssl-libs",
      installed: "3.0.7-27.el9",
      fixed: "3.0.7-28.el9",
    },
    {
      id: "CVE-2026-0001",
      severity: "CRITICAL",
      packageName: "zlib",
      installed: "1.2.11-40.el9",
      fixed: "1.2.11-41.el9",
    },
    {
      id: "CVE-2026-0002",
      severity: "HIGH",
      packageName: "sqlite|libs<script>**bold**_under_",
      installed: "3.34\t1\u0007  broken",
      fixed: "3.34.1-12.el9_9 & more",
    },
    {
      id: "CVE-2026-0001",
      severity: "CRITICAL",
      packageName: "zlib",
      installed: "1.2.11-40.el9",
      fixed: "1.2.11-41.el9",
    },
  ];
  const packageResults = packageRows.map((row) =>
    packageResult(row.id, {
      packageName: row.packageName,
      installed: row.installed,
      fixed: row.fixed,
      severity: row.severity,
      ruleIndex: 7,
    }),
  );
  const secretResult = otherResult("secret-rule", "Secret", { ruleIndex: 2 });
  const misconfigurationResult = otherResult("DS002", "Misconfiguration", { ruleIndex: 1 });
  const rules = [
    trivyRule("secret-rule", "Secret"),
    trivyRule("CVE-2026-0002"),
    trivyRule("DS002", "Misconfiguration"),
    trivyRule("CVE-2026-0001"),
    trivyRule("CVE-2026-0003"),
  ];
  const result = executeCase({
    gateOutcome: "failure",
    gate: sarifReport({
      rules,
      results: [
        secretResult,
        packageResults[0],
        packageResults[2],
        misconfigurationResult,
        packageResults[1],
        packageResults[3],
      ],
    }),
  });
  try {
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.outputs.blocking_evidence, "true");
    const summary = result.summary;
    assert.ok(summary.includes("Blocking findings reported"));
    assertNoCleanClaim(summary);
    const rows = dataRows(summary);
    assert.equal(rows.length, 4);
    const sortedRows = packageRows
      .map((row) => ({
        id: row.id,
        severity: row.severity,
        package: row.packageName,
        installed: row.installed,
        fixed: row.fixed,
      }))
      .sort(compareRows);
    assert.deepEqual(
      rows.map((cells) => cells[0]),
      sortedRows.map((row) => row.id),
    );
    assert.equal(
      rows.filter((cells) => cells[0] === "CVE-2026-0001").length,
      2,
      "duplicate package findings must remain separate rows",
    );
    assert.match(summary, /(?:displayed|shown|total)[^\n]*\b4\b/iu);
    assert.match(summary, /omit[^\n]*\b0\b/iu);
    assert.match(summary, /Other findings:\s*2/u);
    assert.ok(summary.includes("gate-evidence.json"), "other findings must point at safe evidence");
    assert.ok(!summary.includes("retained SARIF"), "must not point at unuploaded raw SARIF");
    const header = summary.split("\n").find((line) => line.includes("Installed"));
    assert.ok(header, "summary must render a table with an Installed column");
    for (const cell of ["ID", "Severity", "Package", "Installed", "Fixed"]) {
      assert.ok(header.includes(cell), `table header is missing ${cell}`);
    }
    for (const cells of rows) {
      assert.equal(cells.length, 5);
      for (const cell of cells) assertCellSafe(cell);
    }
    const malicious = rows.find((cells) => cells[0] === "CVE-2026-0002");
    assert.ok(malicious, "malicious package row missing");
    assert.ok(!malicious[2].includes("<script>"));
    assert.ok(!malicious[2].includes("**"));
    assert.ok(!malicious[2].includes("|"));
    assert.ok(!malicious[3].includes("\t"));
    assert.ok(!malicious[3].includes("\u0007"));
    assert.equal(malicious[3], "3.34 1 broken");
    assert.match(malicious[2], /&#(?:x[0-9a-f]+|\d+);/iu);
    assert.match(malicious[4], /&#(?:x[0-9a-f]+|\d+);/iu);

    const gate = result.parsed("gate-evidence.json");
    assertJsonKeys(gate, [
      "imageRef",
      "imageId",
      "gateOutcome",
      "vulnerabilities",
      "otherFindingCount",
    ]);
    assert.equal(gate.gateOutcome, "failure");
    assert.equal(gate.vulnerabilities.length, 4);
    assert.equal(gate.otherFindingCount, 2);
    for (const row of gate.vulnerabilities) {
      assertJsonKeys(row, ["id", "severity", "package", "installed", "fixed"]);
    }
    const rowsById = gate.vulnerabilities.filter((row) => row.id === "CVE-2026-0001");
    assert.equal(rowsById.length, 2, "gate evidence must preserve duplicate occurrences");
    assert.ok(!("runId" in gate) && !("runAttempt" in gate) && !("checkout" in gate));
    assertSafeOutputs(result);
  } finally {
    cleanup(result);
  }
});

test("K6 SARIF rules resolve by id and package messages are fully validated", () => {
  const first = packageResult("CVE-2026-1001", {
    packageName: "openssl-libs",
    installed: "3.0.7-27.el9",
    fixed: "3.0.7-28.el9",
    ruleIndex: 3,
  });
  const language = packageResult("CVE-2026-1002", {
    packageName: "com.fasterxml.jackson.core:jackson-databind",
    installed: "2.17.0",
    fixed: "2.17.1",
    severity: "CRITICAL",
    ruleIndex: 0,
  });
  const secret = otherResult("secret-rule", "Secret", { ruleIndex: 1 });
  const rules = [
    trivyRule("secret-rule", "Secret"),
    trivyRule("CVE-2026-1002", "LanguageSpecificPackageVulnerability"),
    trivyRule("CVE-2026-1001", "OsPackageVulnerability"),
  ];
  const result = executeCase({
    gateOutcome: "failure",
    gate: sarifReport({
      rules,
      results: [language, secret, first],
    }),
  });
  try {
    assert.equal(result.status, 0, result.stderr);
    const gate = result.parsed("gate-evidence.json");
    assert.deepEqual(
      gate.vulnerabilities.map((row) => row.id),
      ["CVE-2026-1002", "CVE-2026-1001"],
    );
    assert.equal(gate.otherFindingCount, 1);
    assert.ok(result.summary.includes("Other findings: 1"));
    assert.ok(result.summary.includes("gate-evidence.json"));
  } finally {
    cleanup(result);
  }

  const badCases = [
    [
      "message vulnerability id disagrees",
      packageResult("CVE-2026-2001", { messageId: "CVE-2026-9999" }),
    ],
    ["severity is outside the gate", packageResult("CVE-2026-2002", { severity: "MEDIUM" })],
    ["package is blank", packageResult("CVE-2026-2003", { packageName: " " })],
    ["installed version is blank", packageResult("CVE-2026-2004", { installed: "" })],
    ["fixed version is blank", packageResult("CVE-2026-2005", { fixed: "" })],
    [
      "missing fixed line",
      {
        ...packageResult("CVE-2026-2006"),
        message: {
          text: [
            "Package: sqlite-libs",
            "Installed Version: 3.34.1-11.el9_8",
            "Vulnerability CVE-2026-2006",
            "Severity: HIGH",
            "not a fixed version line",
          ].join("\n"),
        },
      },
    ],
    [
      "non-indexed message text",
      { ...packageResult("CVE-2026-2007"), message: { text: `${marker} only one line` } },
    ],
    ["matching rule is absent", { ...packageResult("CVE-2026-2008"), ruleId: "CVE-2026-missing" }],
    ["matching rule has no name", packageResult("CVE-2026-2009")],
  ];
  for (const [label, badResult] of badCases) {
    const badRules =
      label === "matching rule has no name"
        ? [{ id: "CVE-2026-2009", description: marker }]
        : label === "matching rule is absent"
          ? [{ id: "CVE-2026-other", name: "OsPackageVulnerability" }]
          : undefined;
    const bad = executeCase({
      gateOutcome: "failure",
      gate: sarifReport({ results: [badResult], rules: badRules }),
    });
    try {
      assert.equal(bad.status, 1, `${label}: ${bad.stderr}`);
      assertErrorSummary(bad, stepLabels[4], /report (?:invalid|image mismatch)/u);
      assert.equal(bad.evidence["gate-evidence.json"], undefined, label);
      assert.equal(dataRows(bad.summary).length, 0, `${label}: must not render partial rows`);
      assertNoBlockingClaim(bad.summary);
      assertSafeOutputs(bad);
    } finally {
      cleanup(bad);
    }
  }

  const malformed = executeCase({
    gateOutcome: "failure",
    gate: sarifReport({
      results: [
        packageResult("CVE-2026-3001"),
        packageResult("CVE-2026-3001", { severity: "MEDIUM" }),
      ],
    }),
  });
  try {
    assert.equal(malformed.status, 1);
    assertErrorSummary(malformed, stepLabels[4], /report invalid/u);
    assert.equal(malformed.evidence["gate-evidence.json"], undefined);
    assert.equal(dataRows(malformed.summary).length, 0);
  } finally {
    cleanup(malformed);
  }
});

test("K6 malformed or mismatched gate SARIF fails closed with static reasons", () => {
  const cases = [
    {
      label: "schema version",
      gate: sarifReport({ version: "2.0.0" }),
      reason: /report invalid/u,
    },
    { label: "zero runs", gate: sarifReport({ runs: [] }), reason: /report invalid/u },
    {
      label: "two runs",
      gate: sarifReport({ runs: [sarifReport().runs[0], sarifReport().runs[0]] }),
      reason: /report invalid/u,
    },
    {
      label: "wrong scanner",
      gate: sarifReport({ driverName: "Other scanner" }),
      reason: /report invalid/u,
    },
    {
      label: "non-array results",
      gate: (() => {
        const report = sarifReport();
        report.runs[0].results = {};
        return report;
      })(),
      reason: /report invalid/u,
    },
    {
      label: "missing run properties",
      gate: (() => {
        const report = sarifReport();
        delete report.runs[0].properties;
        return report;
      })(),
      reason: /report (?:invalid|image mismatch)/u,
    },
    {
      label: "image name mismatch",
      gate: sarifReport({ imageName: otherImages[0] }),
      reason: /report image mismatch/u,
    },
    {
      label: "image name blank",
      gate: sarifReport({ imageName: "" }),
      reason: /report (?:invalid|image mismatch)/u,
    },
    {
      label: "image id mismatch",
      gate: sarifReport({ imageID: otherImageId }),
      reason: /report image mismatch/u,
    },
    {
      label: "image id blank",
      gate: sarifReport({ imageID: "" }),
      reason: /report (?:invalid|image mismatch)/u,
    },
    {
      label: "missing rules",
      gate: sarifReport({ results: [packageResult("CVE-2026-4001")], rules: [] }),
      reason: /report invalid/u,
    },
    {
      label: "non-array rules",
      gate: sarifReport({ results: [packageResult("CVE-2026-4002")], rules: {} }),
      reason: /report invalid/u,
    },
    {
      label: "non-array result",
      gate: (() => {
        const report = sarifReport();
        report.runs[0].results = [null];
        return report;
      })(),
      reason: /report invalid/u,
    },
  ];
  for (const entry of cases) {
    const result = executeCase({ gateOutcome: "failure", gate: entry.gate });
    try {
      assert.equal(result.status, 1, `${entry.label}: ${result.stderr}`);
      assertErrorSummary(result, stepLabels[4], entry.reason);
      assert.equal(result.outputs.blocking_evidence, "false", entry.label);
      assert.equal(result.evidence["gate-evidence.json"], undefined, entry.label);
      assert.equal(dataRows(result.summary).length, 0, entry.label);
      assertNoBlockingClaim(result.summary);
      assertSafeOutputs(result);
    } finally {
      cleanup(result);
    }
  }

  for (const [label, gateValue, reason] of [
    ["missing SARIF", absent, /report missing or unreadable/u],
    ["unreadable SARIF", "{broken", /report invalid/u],
  ]) {
    const result = executeCase({ gateOutcome: "failure", gate: gateValue });
    try {
      assert.equal(result.status, 1, label);
      assertErrorSummary(result, stepLabels[4], reason);
      assert.equal(result.evidence["gate-evidence.json"], undefined);
    } finally {
      cleanup(result);
    }
  }
});

test("K6 gate outcomes and reports must agree before any gate projection", () => {
  const blockedRow = packageResult("CVE-2026-5001", {
    packageName: "openssl-libs",
    installed: "3.0.7-27.el9",
    fixed: "3.0.7-28.el9",
  });
  const other = otherResult("secret-rule", "Secret");
  const cases = [
    {
      label: "success with findings",
      gateOutcome: "success",
      gate: sarifReport({ results: [blockedRow] }),
      reason: /scan outcome and report disagree/u,
    },
    {
      label: "failure with empty results",
      gateOutcome: "failure",
      gate: sarifReport({ results: [] }),
      reason: /scan outcome and report disagree/u,
    },
    {
      label: "success with other findings",
      gateOutcome: "success",
      gate: sarifReport({ results: [other], rules: [trivyRule("secret-rule", "Secret")] }),
      reason: /scan outcome and report disagree/u,
    },
  ];
  for (const entry of cases) {
    const result = executeCase({ gateOutcome: entry.gateOutcome, gate: entry.gate });
    try {
      assert.equal(result.status, 1, entry.label);
      assertErrorSummary(result, stepLabels[4], entry.reason);
      assert.equal(result.outputs.blocking_evidence, "false", entry.label);
      assert.equal(result.evidence["gate-evidence.json"], undefined, entry.label);
      assert.equal(dataRows(result.summary).length, 0, entry.label);
      assertNoBlockingClaim(result.summary);
      assertNoCleanClaim(result.summary);
      assertSafeOutputs(result);
    } finally {
      cleanup(result);
    }
  }

  for (const [label, outcome] of [
    ["skipped", "skipped"],
    ["unset", absent],
    ["unrecognized", "neutral"],
    ["cancelled", "cancelled"],
  ]) {
    const env = {};
    if (outcome === absent) env.KEYCLOAK_GATE_OUTCOME = undefined;
    else env.KEYCLOAK_GATE_OUTCOME = outcome;
    const result = executeCase({ env });
    try {
      assert.equal(result.status, 1, label);
      assertErrorSummary(
        result,
        stepLabels[4],
        /(?:did not run|skipped|unset|neutral|cancelled)/iu,
      );
      assertStepOutcome(result.summary, stepLabels[4], outcome === absent ? "unset" : outcome);
      assert.equal(result.evidence["gate-evidence.json"], undefined, label);
      assert.equal(dataRows(result.summary).length, 0, label);
      assertNoCleanClaim(result.summary);
      assertNoBlockingClaim(result.summary);
      assertSafeOutputs(result);
    } finally {
      cleanup(result);
    }
  }

  const otherOnly = executeCase({
    gateOutcome: "failure",
    gate: sarifReport({ results: [other], rules: [trivyRule("secret-rule", "Secret")] }),
  });
  try {
    assert.equal(otherOnly.status, 0, otherOnly.stderr);
    assert.ok(otherOnly.summary.includes("Blocking findings reported"));
    assert.match(otherOnly.summary, /Other findings:\s*1/u);
    assert.ok(otherOnly.summary.includes("gate-evidence.json"));
    assert.equal(dataRows(otherOnly.summary).length, 0);
    assert.deepEqual(otherOnly.parsed("gate-evidence.json"), {
      imageRef,
      imageId,
      gateOutcome: "failure",
      vulnerabilities: [],
      otherFindingCount: 1,
    });
    assertSafeOutputs(otherOnly);
  } finally {
    cleanup(otherOnly);
  }
});

test("K6 supporting JSON projections bind the image and allow only documented structures", () => {
  const row = sourceVulnerability();
  const missingOptional = sourceVulnerability({
    VulnerabilityID: "CVE-2026-6002",
    FixedVersion: undefined,
    Status: undefined,
  });
  const duplicate = sourceVulnerability();
  const valid = supportingReport({
    vulnerabilities: [row, missingOptional, duplicate, missingOptional],
  });
  const emptyResults = supportingReport();
  delete emptyResults.Results;
  const emptyTarget = supportingReport();
  delete emptyTarget.Results[0].Vulnerabilities;

  const result = executeCase({
    all: valid,
    fixable: emptyTarget,
    gate: sarifReport({ results: [] }),
  });
  try {
    assert.equal(result.status, 0, result.stderr);
    const all = result.parsed("all-vulnerabilities.json");
    assertJsonKeys(all, ["imageRef", "imageId", "sourceFingerprint", "vulnerabilities"]);
    assert.equal(all.vulnerabilities.length, 4);
    assert.deepEqual(all.vulnerabilities[0], {
      id: "CVE-2026-119373",
      severity: "HIGH",
      package: "sqlite-libs",
      installed: "3.34.1-11.el9_8",
      fixed: "3.34.1-12.el9_9",
      status: "fixed",
    });
    assert.deepEqual(all.vulnerabilities[1], {
      id: "CVE-2026-6002",
      severity: "HIGH",
      package: "sqlite-libs",
      installed: "3.34.1-11.el9_8",
      fixed: "",
      status: "",
    });
    assert.equal(all.vulnerabilities.filter((entry) => entry.id === "CVE-2026-119373").length, 2);
    assert.deepEqual(result.parsed("fixable-vulnerabilities.json"), {
      imageRef,
      imageId,
      sourceFingerprint,
      vulnerabilities: [],
    });
    assertSafeOutputs(result);
  } finally {
    cleanup(result);
  }

  const empty = executeCase({
    all: emptyResults,
    fixable: supportingReport({ vulnerabilities: [] }),
    gate: sarifReport({ results: [] }),
  });
  try {
    assert.equal(empty.status, 0, empty.stderr);
    assert.deepEqual(empty.parsed("all-vulnerabilities.json"), {
      imageRef,
      imageId,
      sourceFingerprint,
      vulnerabilities: [],
    });
    assert.deepEqual(empty.parsed("fixable-vulnerabilities.json").vulnerabilities, []);
  } finally {
    cleanup(empty);
  }

  const invalidStructure = /(?:report invalid|malformed|invalid)/iu;
  const invalidImage = /(?:report image mismatch|image mismatch|mismatch|invalid)/iu;
  const invalidCases = [
    ["results null", { ...supportingReport(), Results: null }, invalidStructure],
    ["results object", { ...supportingReport(), Results: {} }, invalidStructure],
    [
      "target vulnerabilities null",
      {
        ...supportingReport(),
        Results: [{ Target: "x", Class: "os-pkgs", Vulnerabilities: null }],
      },
      invalidStructure,
    ],
    [
      "target vulnerabilities object",
      {
        ...supportingReport(),
        Results: [{ Target: "x", Class: "os-pkgs", Vulnerabilities: {} }],
      },
      invalidStructure,
    ],
    [
      "null vulnerability",
      {
        ...supportingReport(),
        Results: [{ Target: "x", Class: "os-pkgs", Vulnerabilities: [null] }],
      },
      invalidStructure,
    ],
    [
      "missing vulnerability id",
      {
        ...supportingReport(),
        Results: [
          {
            Target: "x",
            Vulnerabilities: [{ Severity: "HIGH", PkgName: "x", InstalledVersion: "1" }],
          },
        ],
      },
      invalidStructure,
    ],
    [
      "blank severity",
      {
        ...supportingReport(),
        Results: [{ Target: "x", Vulnerabilities: [sourceVulnerability({ Severity: " " })] }],
      },
      invalidStructure,
    ],
    [
      "blank package",
      {
        ...supportingReport(),
        Results: [{ Target: "x", Vulnerabilities: [sourceVulnerability({ PkgName: "" })] }],
      },
      invalidStructure,
    ],
    [
      "non-string installed",
      {
        ...supportingReport(),
        Results: [{ Target: "x", Vulnerabilities: [sourceVulnerability({ InstalledVersion: 1 })] }],
      },
      invalidStructure,
    ],
    [
      "null fixed",
      {
        ...supportingReport(),
        Results: [{ Target: "x", Vulnerabilities: [sourceVulnerability({ FixedVersion: null })] }],
      },
      invalidStructure,
    ],
    [
      "array status",
      {
        ...supportingReport(),
        Results: [{ Target: "x", Vulnerabilities: [sourceVulnerability({ Status: [] })] }],
      },
      invalidStructure,
    ],
    ["artifact mismatch", { ...supportingReport(), ArtifactName: otherImages[0] }, invalidImage],
    [
      "image id mismatch",
      {
        ...supportingReport(),
        Metadata: { ...supportingReport().Metadata, ImageID: otherImageId },
      },
      invalidImage,
    ],
    [
      "label mismatch",
      {
        ...supportingReport(),
        Metadata: {
          ...supportingReport().Metadata,
          ImageConfig: {
            ...supportingReport().Metadata.ImageConfig,
            config: {
              ...supportingReport().Metadata.ImageConfig.config,
              Labels: { "org.teck.cloud.source-sha256": "f".repeat(64) },
            },
          },
        },
      },
      invalidImage,
    ],
    [
      "missing labels",
      {
        ...supportingReport(),
        Metadata: {
          ...supportingReport().Metadata,
          ImageConfig: {
            ...supportingReport().Metadata.ImageConfig,
            config: {},
          },
        },
      },
      invalidImage,
    ],
  ];

  for (const [label, badReport, reason] of invalidCases) {
    const bad = executeCase({
      all: badReport,
      fixable: supportingReport({ vulnerabilities: [] }),
      gate: sarifReport({ results: [] }),
    });
    try {
      assert.equal(bad.status, 1, `${label}: ${bad.stderr}`);
      assertErrorSummary(bad, stepLabels[1], reason, { reportingError: true });
      assert.equal(bad.evidence["all-vulnerabilities.json"], undefined, label);
      assert.ok(
        bad.evidence["fixable-vulnerabilities.json"],
        `${label}: independent projection lost`,
      );
      const gate = bad.evidence["gate-evidence.json"];
      if (gate !== undefined) {
        assert.deepEqual(JSON.parse(gate), {
          imageRef,
          imageId,
          gateOutcome: "success",
          vulnerabilities: [],
          otherFindingCount: 0,
        });
      }
      assertNoCleanClaim(bad.summary);
      assertSafeOutputs(bad);
    } finally {
      cleanup(bad);
    }
  }

  for (const [label, value, reason] of [
    [
      "missing all report",
      absent,
      /(?:report missing or unreadable|missing|unreadable|unavailable)/iu,
    ],
    ["malformed all report", "{not json", invalidStructure],
  ]) {
    const bad = executeCase({ all: value, gate: sarifReport({ results: [] }) });
    try {
      assert.equal(bad.status, 1, label);
      assertErrorSummary(bad, stepLabels[1], reason, { reportingError: true });
      assert.equal(bad.evidence["all-vulnerabilities.json"], undefined);
      assert.ok(bad.evidence["fixable-vulnerabilities.json"]);
    } finally {
      cleanup(bad);
    }
  }

  const many = Array.from({ length: 150 }, (_, index) =>
    sourceVulnerability({
      VulnerabilityID: `CVE-2026-${String(index).padStart(4, "0")}`,
      PkgName: `package-${index}`,
    }),
  );
  const large = executeCase({ all: supportingReport({ vulnerabilities: many }) });
  try {
    assert.equal(large.status, 0, large.stderr);
    assert.equal(large.parsed("all-vulnerabilities.json").vulnerabilities.length, 150);
  } finally {
    cleanup(large);
  }

  const bothBad = executeCase({
    all: { ...supportingReport(), Results: null },
    fixable: { ...supportingReport(), ArtifactName: otherImages[0] },
    gateOutcome: "failure",
    gate: sarifReport({ results: [packageResult("CVE-2026-6100")] }),
  });
  try {
    assert.equal(bothBad.status, 1);
    assert.equal(bothBad.outputs.blocking_evidence, "true");
    assert.match(bothBad.summary, /(?:Scanner or report error|Reporting error)/u);
    assert.match(bothBad.summary, /incomplete/iu);
    assert.equal(bothBad.evidence["all-vulnerabilities.json"], undefined);
    assert.equal(bothBad.evidence["fixable-vulnerabilities.json"], undefined);
    assert.ok(
      bothBad.evidence["gate-evidence.json"],
      "independent valid gate evidence must remain",
    );
    assert.equal(bothBad.parsed("gate-evidence.json").vulnerabilities.length, 1);
    assertNoCleanClaim(bothBad.summary);
    assertSafeOutputs(bothBad);
  } finally {
    cleanup(bothBad);
  }
});

test("K6 provenance must be current, same-image and all strings before projection", () => {
  const mismatchCases = [
    ["run id mismatch", { runId: "99999999999" }],
    ["run attempt mismatch", { runAttempt: "2" }],
    ["checkout mismatch", { checkout: "9".repeat(40) }],
    ["parents not ordered from checkout", { parents: `${parentSha} ${checkoutSha}` }],
    ["parents lack checkout", { parents: `${parentSha} ${mergeParentSha}` }],
    ["image ref mismatch", { imageRef: otherImages[0] }],
    ["image id mismatch", { imageId: otherImageId }],
    ["fingerprint not hex", { sourceFingerprint: "z".repeat(64) }],
    ["base image is not a string", { baseImage: 42 }],
    ["base image missing", { baseImage: undefined }],
    ["run attempt is not a string", { runAttempt: 1 }],
  ];
  for (const [label, overrides] of mismatchCases) {
    const result = executeCase({
      provenance: provenance(overrides),
      gate: sarifReport({ results: [] }),
    });
    try {
      assert.equal(result.status, 1, `${label}: ${result.stderr}`);
      assertErrorSummary(result, stepLabels[0], /provenance|report (?:invalid|mismatch)/iu);
      assert.ok(result.summary.includes("not verified"), `${label}: must say not verified`);
      for (const name of outputNames.slice(0, 3)) {
        assert.equal(result.evidence[name], undefined, `${label}: ${name} must be absent`);
      }
      assertNoCleanClaim(result.summary);
      assertSafeOutputs(result);
    } finally {
      cleanup(result);
    }
  }

  for (const [label, value, reason] of [
    ["missing provenance", absent, /report missing or unreadable/u],
    ["malformed provenance", "{broken", /report invalid/u],
  ]) {
    const result = executeCase({ provenance: value });
    try {
      assert.equal(result.status, 1, label);
      assertErrorSummary(result, stepLabels[0], reason);
      assert.ok(result.summary.includes("not verified"));
      assert.equal(result.evidence["all-vulnerabilities.json"], undefined);
      assert.equal(result.evidence["gate-evidence.json"], undefined);
    } finally {
      cleanup(result);
    }
  }

  const failedProvenance = executeCase({
    env: { KEYCLOAK_PROVENANCE_OUTCOME: "failure" },
  });
  try {
    assert.equal(failedProvenance.status, 1);
    assertErrorSummary(failedProvenance, stepLabels[0], /failure|did not succeed/iu);
    assertStepOutcome(failedProvenance.summary, stepLabels[0], "failure");
    assert.match(failedProvenance.summary, /did not complete verification/iu);
    assert.ok(failedProvenance.summary.includes("not verified"));
    assert.equal(failedProvenance.evidence["all-vulnerabilities.json"], undefined);
    assert.equal(failedProvenance.evidence["gate-evidence.json"], undefined);
    assertSafeOutputs(failedProvenance);
  } finally {
    cleanup(failedProvenance);
  }

  const missingImageId = executeCase({
    env: { KEYCLOAK_IMAGE_ID: "" },
  });
  try {
    assert.equal(missingImageId.status, 1);
    assertErrorSummary(missingImageId, stepLabels[0], /provenance|report (?:invalid|mismatch)/iu);
    assert.ok(missingImageId.summary.includes("not verified"));
    assert.equal(missingImageId.evidence["all-vulnerabilities.json"], undefined);
  } finally {
    cleanup(missingImageId);
  }
});

test("K6 summary bounds the table, sorts five values and truncates 128 code points", () => {
  const longAscii = "x".repeat(180);
  const longEmoji = "😀".repeat(140);
  const rows = Array.from({ length: 105 }, (_, index) => {
    const id = `CVE-2026-${String(index).padStart(4, "0")}`;
    const group = index % 2 === 0 ? "CRITICAL" : "HIGH";
    return {
      id,
      severity: group,
      packageName:
        index === 50 ? `${longEmoji}<|>*_\`[]` : `package-${String(index).padStart(4, "0")}`,
      installed: index === 51 ? longAscii : `1.0.${index}`,
      fixed: index === 52 ? `${longAscii}&` : `1.1.${index}`,
    };
  });
  const results = rows.map((row) =>
    packageResult(row.id, {
      packageName: row.packageName,
      installed: row.installed,
      fixed: row.fixed,
      severity: row.severity,
    }),
  );
  // Deliberately reverse the report order so sorting is observable.
  const reversed = [...results].reverse();
  const result = executeCase({
    gateOutcome: "failure",
    gate: sarifReport({ results: reversed }),
  });
  try {
    assert.equal(result.status, 0, result.stderr);
    const expected = rows
      .map((row) => ({
        id: row.id,
        severity: row.severity,
        package: row.packageName,
        installed: row.installed,
        fixed: row.fixed,
      }))
      .sort(compareRows);
    const rendered = dataRows(result.summary);
    assert.equal(rendered.length, 100, "summary must display at most 100 rows");
    assert.deepEqual(
      rendered.map((cells) => cells[0]),
      expected.slice(0, 100).map((row) => row.id),
    );
    assert.match(result.summary, /(?:displayed|shown|total)[^\n]*\b105\b/iu);
    assert.match(result.summary, /omit[^\n]*\b5\b/iu);
    assert.ok(result.summary.includes("gate-evidence.json"));
    assert.ok(!result.summary.includes("retained SARIF"));
    for (const cells of rendered) {
      for (const cell of cells) assertCellSafe(cell);
    }
    const emojiCells = rendered.find((cells) => cells[0] === "CVE-2026-0050");
    assert.ok(emojiCells, "the long Unicode row must be displayed");
    assert.ok(
      Array.from(emojiCells[2]).length > 64,
      "128 code points must not be applied as UTF-16 code units",
    );
    assert.ok(Array.from(emojiCells[2]).length <= 128);
    const gate = result.parsed("gate-evidence.json");
    assert.equal(gate.vulnerabilities.length, 105, "artifact rows must not be capped");
    for (const row of gate.vulnerabilities) {
      assertJsonKeys(row, ["id", "severity", "package", "installed", "fixed"]);
    }
    const retained = gate.vulnerabilities.find((row) => row.id === "CVE-2026-0050");
    assert.ok(retained, "the long Unicode row must remain in complete evidence");
    assert.equal(retained.package, rows[50].packageName, "artifact values must not be truncated");
    assert.ok(Array.from(retained.package).length > 128);
    const retainedInstalled = gate.vulnerabilities.find((row) => row.id === "CVE-2026-0051");
    assert.equal(retainedInstalled.installed, longAscii);
    assertSafeOutputs(result);
  } finally {
    cleanup(result);
  }

  const sortedResult = executeCase({
    gateOutcome: "failure",
    gate: sarifReport({
      results: [
        packageResult("CVE-2026-9000", {
          severity: "HIGH",
          packageName: "b",
          installed: "1",
          fixed: "1",
        }),
        packageResult("CVE-2026-9000", {
          severity: "CRITICAL",
          packageName: "a",
          installed: "2",
          fixed: "2",
        }),
        packageResult("CVE-2026-9000", {
          severity: "CRITICAL",
          packageName: "a",
          installed: "1",
          fixed: "2",
        }),
        packageResult("CVE-2026-9000", {
          severity: "CRITICAL",
          packageName: "a",
          installed: "1",
          fixed: "1",
        }),
      ],
    }),
  });
  try {
    assert.equal(sortedResult.status, 0, sortedResult.stderr);
    assert.deepEqual(dataRows(sortedResult.summary), [
      ["CVE-2026-9000", "CRITICAL", "a", "1", "1"],
      ["CVE-2026-9000", "CRITICAL", "a", "1", "2"],
      ["CVE-2026-9000", "CRITICAL", "a", "2", "2"],
      ["CVE-2026-9000", "HIGH", "b", "1", "1"],
    ]);
    assertSafeOutputs(sortedResult);
  } finally {
    cleanup(sortedResult);
  }
});

test("K6 earlier outcomes take precedence and every write failure is a reporting error", () => {
  const firstFailure = executeCase({
    env: {
      KEYCLOAK_ALL_OUTCOME: "failure",
      KEYCLOAK_FIXABLE_OUTCOME: "failure",
      KEYCLOAK_RECHECK_OUTCOME: "failure",
      KEYCLOAK_GATE_OUTCOME: "skipped",
    },
    gate: sarifReport({ results: [packageResult("CVE-2026-7001")] }),
  });
  try {
    assert.equal(firstFailure.status, 1);
    assert.equal(firstFailure.outputs.blocking_evidence, "false");
    assertErrorSummary(
      firstFailure,
      stepLabels[1],
      /failure|did not succeed|step did not succeed/iu,
    );
    assertStepOutcome(firstFailure.summary, stepLabels[1], "failure");
    assert.match(firstFailure.summary, /did not complete verification/iu);
    assert.equal(firstFailure.evidence["all-vulnerabilities.json"], undefined);
    assert.equal(firstFailure.evidence["fixable-vulnerabilities.json"], undefined);
    assert.equal(firstFailure.evidence["gate-evidence.json"], undefined);
    assert.equal(dataRows(firstFailure.summary).length, 0);
    assertNoCleanClaim(firstFailure.summary);
    assertNoBlockingClaim(firstFailure.summary);
    assertSafeOutputs(firstFailure);
  } finally {
    cleanup(firstFailure);
  }

  const recheckFailure = executeCase({
    env: { KEYCLOAK_RECHECK_OUTCOME: "failure" },
    gateOutcome: "failure",
    gate: sarifReport({ results: [packageResult("CVE-2026-7002")] }),
    beforeRun: (fixture) => {
      fs.writeFileSync(path.join(fixture.evidenceDirectory, "gate-evidence.json"), marker);
    },
  });
  try {
    assert.equal(recheckFailure.status, 1);
    assert.equal(recheckFailure.outputs.blocking_evidence, "false");
    assertErrorSummary(
      recheckFailure,
      stepLabels[3],
      /failure|did not succeed|step did not succeed/iu,
    );
    assert.match(recheckFailure.summary, /did not complete verification/iu);
    assert.equal(dataRows(recheckFailure.summary).length, 0);
    assertNoBlockingClaim(recheckFailure.summary);
    assertNoCleanClaim(recheckFailure.summary);
    assert.ok(recheckFailure.evidence["all-vulnerabilities.json"]);
    assert.ok(recheckFailure.evidence["fixable-vulnerabilities.json"]);
    assert.equal(
      recheckFailure.evidence["gate-evidence.json"],
      undefined,
      "an unevaluated gate must not leave a stale projection to upload",
    );
    assertSafeOutputs(recheckFailure);
  } finally {
    cleanup(recheckFailure);
  }

  for (const entry of [
    {
      label: "all projection",
      existing: "all-vulnerabilities.json",
      remaining: ["fixable-vulnerabilities.json", "gate-evidence.json", "summary.md"],
    },
    {
      label: "fixable projection",
      existing: "fixable-vulnerabilities.json",
      remaining: ["all-vulnerabilities.json", "gate-evidence.json", "summary.md"],
    },
  ]) {
    const result = executeCase({
      beforeRun: (fixture) => {
        fs.writeFileSync(path.join(fixture.evidenceDirectory, entry.existing), marker);
      },
    });
    try {
      assert.equal(result.status, 1, entry.label);
      assert.equal(result.outputs.blocking_evidence, "false", entry.label);
      assert.match(result.summary, /(?:Scanner or report error|Reporting error)/u);
      const evidenceNames = fs.readdirSync(result.fixture.evidenceDirectory).sort();
      assert.deepEqual(evidenceNames, [...entry.remaining].sort(), `${entry.label}: stale file`);
      const selected = selectUploadFiles(
        workflowStep(readWorkflow(), "Upload Keycloak image scan evidence"),
        {
          repo: result.fixture.repo,
          runner: result.fixture.runner,
          includeHidden: true,
        },
      );
      assert.ok(
        !selected.some((file) => path.basename(file) === entry.existing),
        `${entry.label}: failed destination must not be selectable`,
      );
      for (const file of selected) {
        const absolute = path.isAbsolute(file) ? file : path.join(result.fixture.repo, file);
        assert.ok(!fs.readFileSync(absolute, "utf8").includes(marker), `${file} leaked a marker`);
      }
      assertNoCleanClaim(result.summary);
      assertSafeOutputs(result);
    } finally {
      cleanup(result);
    }
  }

  const gateWriteFailure = executeCase({
    gateOutcome: "failure",
    gate: sarifReport({ results: [packageResult("CVE-2026-7003")] }),
    beforeRun: (fixture) => {
      fs.writeFileSync(path.join(fixture.evidenceDirectory, "gate-evidence.json"), marker);
    },
  });
  try {
    assert.equal(gateWriteFailure.status, 1);
    assert.equal(gateWriteFailure.outputs.blocking_evidence, "false");
    assert.match(gateWriteFailure.summary, /(?:Scanner or report error|Reporting error)/u);
    const gateFile = path.join(gateWriteFailure.fixture.evidenceDirectory, "gate-evidence.json");
    assert.equal(fs.existsSync(gateFile), false, "failed gate evidence must not remain");
    // A parsed native finding may remain visible, but the missing projection and
    // reporting failure must not turn into a clean claim or an upload.
    assertNoCleanClaim(gateWriteFailure.summary);
    assert.ok(gateWriteFailure.evidence["all-vulnerabilities.json"]);
    assert.ok(gateWriteFailure.evidence["fixable-vulnerabilities.json"]);
    assert.ok(gateWriteFailure.evidence["summary.md"]);
    for (const cells of dataRows(gateWriteFailure.summary)) {
      for (const cell of cells) assertCellSafe(cell);
    }
    assertSafeOutputs(gateWriteFailure);
  } finally {
    cleanup(gateWriteFailure);
  }

  const summaryWriteFailure = executeCase({
    beforeRun: (fixture) => {
      fs.writeFileSync(path.join(fixture.evidenceDirectory, "summary.md"), marker);
    },
  });
  try {
    assert.equal(summaryWriteFailure.status, 1);
    assert.equal(summaryWriteFailure.outputs.blocking_evidence, "false");
    const summaryFile = path.join(summaryWriteFailure.fixture.evidenceDirectory, "summary.md");
    assert.equal(fs.existsSync(summaryFile), false, "failed summary must not remain");
    assert.equal(summaryWriteFailure.summary, undefined);
    assert.ok(
      !summaryWriteFailure.stepSummary.includes("Passed: no blocking findings"),
      "a staging failure must not publish a clean headline",
    );
    assertNoCleanClaim(summaryWriteFailure.stepSummary);
    assert.match(
      summaryWriteFailure.stepSummary,
      /Scanner or report error\*\*: the native gate reported no blocking findings/iu,
      "the report-error classification must retain the verified native result as diagnostics",
    );
    assert.equal(
      summaryWriteFailure.stepSummary.match(/could not be staged/gu)?.length,
      1,
      "the staging failure must be reported exactly once",
    );
    assert.match(
      summaryWriteFailure.stepSummary,
      /could not be staged[^\n]*upload is withheld[^\n]*not a clean or complete verdict/iu,
    );
    assert.match(summaryWriteFailure.stderr, /summary/iu);
    assert.ok(!summaryWriteFailure.stderr.includes(marker));
    assertSafeOutputs(summaryWriteFailure);
  } finally {
    cleanup(summaryWriteFailure);
  }

  const blockingStagingFailure = executeCase({
    gateOutcome: "failure",
    gate: sarifReport({ results: [packageResult("CVE-2026-7003")] }),
    beforeRun: (fixture) => {
      fs.writeFileSync(path.join(fixture.evidenceDirectory, "summary.md"), marker);
    },
  });
  try {
    assert.equal(blockingStagingFailure.status, 1);
    assert.equal(blockingStagingFailure.outputs.blocking_evidence, "false");
    const stepSummary = blockingStagingFailure.stepSummary;
    assert.ok(stepSummary.includes("Blocking findings reported"));
    assert.deepEqual(
      dataRows(stepSummary),
      [["CVE-2026-7003", "HIGH", "sqlite-libs", "3.34.1-11.el9&#95;8", "3.34.1-12.el9&#95;9"]],
      "a staging failure must not hide verified blocking rows",
    );
    assert.equal(
      stepSummary.match(/could not be staged/gu)?.length,
      1,
      "the staging failure must be reported exactly once",
    );
    assert.ok(
      !stepSummary.includes("in the uploaded evidence artifact"),
      "a withheld upload must not be described as an uploaded artifact",
    );
    assert.match(
      stepSummary,
      /Complete normalized rows are in `gate-evidence\.json`, but the evidence upload is withheld/u,
      "the blocking rows must point at the retained local evidence without claiming an upload",
    );
    assert.ok(
      blockingStagingFailure.evidence["gate-evidence.json"],
      "validated gate evidence must remain available locally when only staging fails",
    );
    assert.equal(
      fs.existsSync(path.join(blockingStagingFailure.fixture.evidenceDirectory, "summary.md")),
      false,
      "failed summary must not remain",
    );
    assertSafeOutputs(blockingStagingFailure);
  } finally {
    cleanup(blockingStagingFailure);
  }

  const appendParent = fs.mkdtempSync(path.join(os.tmpdir(), "teck-keycloak-append-"));
  const appendFailure = executeCase({
    env: { GITHUB_STEP_SUMMARY: path.join(appendParent, "missing", "summary.md") },
  });
  try {
    assert.equal(appendFailure.status, 1);
    assert.match(appendFailure.stderr, /could not be appended to the job summary/iu);
    assert.doesNotMatch(appendFailure.stderr, /could not be staged/iu);
    assert.equal(
      fs.existsSync(path.join(appendFailure.fixture.evidenceDirectory, "summary.md")),
      false,
      "a successfully staged summary must be removed after the Actions append fails",
    );
    assert.equal(appendFailure.summary, undefined);
    assert.equal(appendFailure.stepSummary, undefined, "no step summary was written");
    assert.ok(!appendFailure.stderr.includes(marker));
    assertSafeOutputs(appendFailure);
  } finally {
    cleanup(appendFailure);
    fs.rmSync(appendParent, { recursive: true, force: true });
  }
});

test("K6 upload boundaries contain only the safe five files and never the raw reports", () => {
  const result = executeCase({ gate: sarifReport({ results: [] }) });
  try {
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.outputs.blocking_evidence, "false");
    const workflow = readWorkflow();
    const dedicated = workflowStep(workflow, "Upload Keycloak image scan evidence");
    const broad = workflowStep(workflow, "Upload verification evidence", "images");
    assert.equal(dedicated.with["if-no-files-found"], "error");
    assert.equal(dedicated.with["include-hidden-files"], true);
    assert.equal(dedicated.with["retention-days"], 7);
    assert.match(String(dedicated.with.name), /keycloak-image-scan-\$\{\{\s*github\.sha\s*\}\}/u);

    const reporter = workflowStep(workflow, "Summarize Keycloak image scan");
    assert.equal(reporter.id, "keycloak_report");
    const dedicatedCondition = String(dedicated.if);
    assert.match(dedicatedCondition, /always\(\)/u);
    assert.match(dedicatedCondition, /steps\.keycloak-image\.outputs\.affected\s*==\s*'true'/u);
    assert.match(dedicatedCondition, /steps\.keycloak_report\.outcome\s*==\s*'success'/u);
    assert.match(
      dedicatedCondition,
      /steps\.keycloak_report\.outputs\.blocking_evidence\s*==\s*'true'/u,
    );

    const dedicatedEntries = String(dedicated.with.path)
      .split("\n")
      .map((entry) => entry.trim())
      .filter(Boolean);
    assert.equal(dedicatedEntries.length, 5, "dedicated upload must list exactly five paths");
    assert.deepEqual(
      [result.fixture.files.all, result.fixture.files.fixable, result.fixture.files.gate],
      [
        result.fixture.configured.raw.all,
        result.fixture.configured.raw.fixable,
        result.fixture.configured.raw.gate,
      ],
      "the CLI inputs must be the three workflow-configured Trivy output paths",
    );
    assert.deepEqual(
      [
        result.fixture.files.provenance,
        path.join(result.fixture.evidenceDirectory, "all-vulnerabilities.json"),
        path.join(result.fixture.evidenceDirectory, "fixable-vulnerabilities.json"),
        path.join(result.fixture.evidenceDirectory, "gate-evidence.json"),
        path.join(result.fixture.evidenceDirectory, "summary.md"),
      ],
      Object.values(result.fixture.configured.evidence),
      "the dedicated upload must use the five workflow-configured safe paths",
    );
    const workspace = "$" + "{{ github.workspace }}";
    const runnerTemp = "$" + "{{ runner.temp }}";
    assert.deepEqual(dedicatedEntries, [
      `${workspace}/.artifacts/security/keycloak-image-provenance.json`,
      `${runnerTemp}/teck-keycloak-evidence/all-vulnerabilities.json`,
      `${runnerTemp}/teck-keycloak-evidence/fixable-vulnerabilities.json`,
      `${runnerTemp}/teck-keycloak-evidence/gate-evidence.json`,
      `${runnerTemp}/teck-keycloak-evidence/summary.md`,
    ]);
    for (const entry of dedicatedEntries) {
      assert.ok(
        !entry.includes("*") && !entry.includes("?"),
        `dedicated upload must not glob: ${entry}`,
      );
    }

    const dedicatedFiles = selectUploadFiles(dedicated, {
      repo: result.fixture.repo,
      runner: result.fixture.runner,
      includeHidden: true,
    });
    assert.equal(dedicatedFiles.length, 5, `dedicated inventory: ${dedicatedFiles.join(", ")}`);
    assert.deepEqual(
      dedicatedFiles.map((file) => path.basename(file)).sort(),
      [
        "keycloak-image-provenance.json",
        "all-vulnerabilities.json",
        "fixable-vulnerabilities.json",
        "gate-evidence.json",
        "summary.md",
      ].sort(),
    );
    for (const file of dedicatedFiles) {
      const absolute = path.isAbsolute(file) ? file : path.join(result.fixture.repo, file);
      const content = fs.readFileSync(absolute, "utf8");
      assert.ok(!content.includes(marker), `${file} leaked a marker into the dedicated upload`);
      assert.ok(!rawNames.includes(path.basename(file)), `${file} is a raw report`);
      assert.ok(!absolute.includes("teck-keycloak-trivy"), `${file} is runner-local raw data`);
    }

    const boundary = path.relative(result.fixture.repo, result.fixture.runner);
    assert.ok(boundary.startsWith(".."), "runner temp must be outside the fixture workspace");
    for (const file of rawNames.map((name) => path.join(result.fixture.rawDirectory, name))) {
      assert.ok(fs.existsSync(file), `raw input ${file} must remain runner-local`);
    }
    for (const name of outputNames) {
      const file = path.join(result.fixture.evidenceDirectory, name);
      assert.ok(fs.existsSync(file), `safe evidence ${file} must exist`);
      assert.ok(path.relative(result.fixture.repo, file).startsWith(".."));
    }

    fs.mkdirSync(path.join(result.fixture.repo, "TestResults"), { recursive: true });
    fs.writeFileSync(
      path.join(result.fixture.repo, "TestResults", "result.txt"),
      "ordinary result",
    );
    fs.mkdirSync(path.join(result.fixture.repo, "playwright-report"), { recursive: true });
    fs.writeFileSync(
      path.join(result.fixture.repo, "playwright-report", "index.html"),
      "<html>ordinary report</html>",
    );
    const broadEntries = String(broad.with.path)
      .split("\n")
      .map((entry) => entry.trim())
      .filter(Boolean);
    assert.deepEqual(broadEntries, [".artifacts/", "**/TestResults/", "**/playwright-report/"]);
    assert.equal(broad.with["if-no-files-found"], "ignore");
    assert.equal(broad.with["retention-days"], 7);
    assert.ok(
      broadEntries.every(
        (entry) => !entry.includes("runner.temp") && !entry.includes("teck-keycloak"),
      ),
      "broad upload must stay workspace-only and cannot reach runner-temp evidence",
    );

    // Runner-temp fixtures exercise the other root the broad patterns must not
    // walk. They carry the marker so a wrongly rooted glob fails loudly.
    const runnerTestResults = path.join(result.fixture.runner, "TestResults");
    fs.mkdirSync(runnerTestResults, { recursive: true });
    fs.writeFileSync(path.join(runnerTestResults, "runner-temp.txt"), marker);
    const runnerPlaywright = path.join(result.fixture.runner, "playwright-report");
    fs.mkdirSync(runnerPlaywright, { recursive: true });
    fs.writeFileSync(path.join(runnerPlaywright, "runner-temp.html"), marker);
    const runnerArtifacts = path.join(result.fixture.runner, ".artifacts", "security");
    fs.mkdirSync(runnerArtifacts, { recursive: true });
    fs.writeFileSync(path.join(runnerArtifacts, "keycloak-image-provenance.json"), marker);

    const broadIncludeHidden = broad.with?.["include-hidden-files"] === true;
    const broadFiles = selectUploadFiles(broad, {
      repo: result.fixture.repo,
      runner: result.fixture.runner,
      includeHidden: broadIncludeHidden,
    });
    assert.deepEqual(
      broadFiles,
      ["TestResults/result.txt", "playwright-report/index.html"],
      "broad upload must select only its workspace patterns",
    );
    for (const file of broadFiles) {
      assert.ok(!path.isAbsolute(file), `broad upload selected outside the workspace: ${file}`);
      assert.ok(
        !rawNames.includes(path.basename(file)),
        `broad upload selected raw report ${file}`,
      );
      assert.ok(
        !file.includes("teck-keycloak-trivy"),
        `broad upload selected runner raw data ${file}`,
      );
      assert.ok(!file.includes("teck-keycloak-evidence"), `broad upload selected evidence ${file}`);
      const content = fs.readFileSync(path.join(result.fixture.repo, file), "utf8");
      assert.ok(!content.includes(marker), `broad upload leaked marker from ${file}`);
    }

    // The matcher must see runner-temp globs if one is ever configured, so the
    // exact broad allowlist above is not passing merely because it cannot look.
    const runnerGlobSelection = selectUploadFiles(
      { with: { path: "$" + "{{ runner.temp }}/**/TestResults/" } },
      {
        repo: result.fixture.repo,
        runner: result.fixture.runner,
        includeHidden: false,
      },
    );
    assert.deepEqual(runnerGlobSelection, [path.join(runnerTestResults, "runner-temp.txt")]);
    assertSafeOutputs(result);
  } finally {
    cleanup(result);
  }
});

test("K6 validated blocker evidence survives a supporting projection failure", () => {
  const blockedRow = packageResult("CVE-2026-7201", {
    packageName: "openssl-libs",
    installed: "3.0.7-27.el9",
    fixed: "3.0.7-28.el9",
  });
  const cases = [
    {
      label: "one invalid supporting projection",
      all: { ...supportingReport(), Results: null },
      fixable: supportingReport({ vulnerabilities: [] }),
      projections: ["fixable-vulnerabilities.json"],
    },
    {
      label: "both supporting projections invalid",
      all: { ...supportingReport(), Results: null },
      fixable: { ...supportingReport(), ArtifactName: otherImages[0] },
      projections: [],
    },
    {
      label: "failed exclusive write on the all projection",
      all: supportingReport(),
      fixable: supportingReport({ vulnerabilities: [] }),
      stale: "all-vulnerabilities.json",
      projections: ["fixable-vulnerabilities.json"],
    },
    {
      label: "invalid all projection discards a stale destination",
      all: { ...supportingReport(), Results: null },
      fixable: supportingReport({ vulnerabilities: [] }),
      stale: "all-vulnerabilities.json",
      projections: ["fixable-vulnerabilities.json"],
    },
    {
      label: "failed exclusive write on the fixable projection",
      all: supportingReport(),
      fixable: supportingReport(),
      stale: "fixable-vulnerabilities.json",
      projections: ["all-vulnerabilities.json"],
    },
  ];
  const workflow = readWorkflow();
  const dedicated = workflowStep(workflow, "Upload Keycloak image scan evidence");
  const dedicatedEntries = String(dedicated.with.path)
    .split("\n")
    .map((entry) => entry.trim())
    .filter(Boolean);
  assert.equal(dedicatedEntries.length, 5, "dedicated upload must list exactly five paths");

  for (const entry of cases) {
    const result = executeCase({
      all: entry.all,
      fixable: entry.fixable,
      gateOutcome: "failure",
      gate: sarifReport({ results: [blockedRow] }),
      beforeRun: (fixture) => {
        if (entry.stale) {
          fs.writeFileSync(path.join(fixture.evidenceDirectory, entry.stale), marker);
        }
      },
    });
    try {
      assert.equal(result.status, 1, `${entry.label}: reporter failure must be preserved`);
      assert.equal(result.outputs.blocking_evidence, "true", entry.label);
      assert.match(result.summary, /Blocking findings reported/u);
      assert.match(result.summary, /Reporting error/u);
      assert.match(result.summary, /incomplete/iu);
      assert.equal(dataRows(result.summary).length, 1, entry.label);
      assertNoCleanClaim(result.summary);

      const evidenceDirectory = result.fixture.evidenceDirectory;
      const evidenceNames = fs.readdirSync(evidenceDirectory).sort();
      assert.deepEqual(
        evidenceNames,
        [...entry.projections, "gate-evidence.json", "summary.md"].sort(),
        `${entry.label}: invalid projections must not be staged`,
      );
      if (entry.stale) {
        assert.ok(
          !evidenceNames.includes(entry.stale),
          `${entry.label}: failed destination must not remain selectable`,
        );
      }
      assert.deepEqual(Object.keys(result.parsed("gate-evidence.json")).sort(), [
        "gateOutcome",
        "imageId",
        "imageRef",
        "otherFindingCount",
        "vulnerabilities",
      ]);

      const selected = selectUploadFiles(dedicated, {
        repo: result.fixture.repo,
        runner: result.fixture.runner,
        includeHidden: true,
      });
      const expected = [
        path.relative(result.fixture.repo, result.fixture.files.provenance),
        ...entry.projections.map((name) => path.join(evidenceDirectory, name)),
        path.join(evidenceDirectory, "gate-evidence.json"),
        path.join(evidenceDirectory, "summary.md"),
      ].sort();
      assert.deepEqual(selected, expected, `${entry.label}: upload selection`);
      assert.ok(
        !selected.some((file) => path.basename(file) === entry.stale),
        `${entry.label}: failed destination must not be uploaded`,
      );
      for (const file of selected) {
        const absolute = path.isAbsolute(file) ? file : path.join(result.fixture.repo, file);
        assert.ok(!rawNames.includes(path.basename(file)), `${file} is a raw report`);
        assert.ok(!file.includes("teck-keycloak-trivy"), `${file} is runner-local raw data`);
        assert.ok(
          !fs.readFileSync(absolute, "utf8").includes(marker),
          `${file} leaked a synthetic marker`,
        );
      }
      for (const name of rawNames) {
        assert.ok(
          fs.existsSync(path.join(result.fixture.rawDirectory, name)),
          `${name} must remain runner-local`,
        );
      }
      const summaryRelative = path.relative(
        result.fixture.repo,
        path.join(evidenceDirectory, "summary.md"),
      );
      assert.ok(summaryRelative.startsWith(".."), "summary must stay runner-local");
      assertSafeOutputs(result);
    } finally {
      cleanup(result);
    }
  }

  // The native gate and both raw scans keep their exact enforcement settings.
  const gateStep = workflowStep(workflow, "Gate fixable Keycloak image vulnerabilities");
  assert.equal(gateStep.with["exit-code"], "1");
  assert.equal(gateStep.with["ignore-unfixed"], true);
  assert.equal(gateStep.with.severity, "HIGH,CRITICAL");
  assert.equal(gateStep.with["vuln-type"], "os,library");
  assert.equal(gateStep.with.format, "sarif");
  assert.equal(gateStep.with["limit-severities-for-sarif"], true);
  for (const scan of [
    workflowStep(workflow, "Record all Keycloak image vulnerabilities"),
    workflowStep(workflow, "Record fixable Keycloak image vulnerabilities"),
  ]) {
    assert.equal(scan.with["exit-code"], "0");
    assert.equal(scan.with.format, "json");
    assert.equal(scan.with.severity, "HIGH,CRITICAL");
    assert.equal(scan.with["vuln-type"], "os,library");
  }
});

test("K6 dedicated upload conditions select only current validated evidence", () => {
  const workflow = readWorkflow();
  const dedicated = workflowStep(workflow, "Upload Keycloak image scan evidence");
  const reporter = workflowStep(workflow, "Summarize Keycloak image scan");
  const condition = String(dedicated.if).replace(/\s+/gu, " ").trim();
  assert.equal(
    condition,
    "always() && steps.keycloak-image.outputs.affected == 'true' && " +
      "(steps.keycloak_report.outcome == 'success' || " +
      "steps.keycloak_report.outputs.blocking_evidence == 'true')",
    "the dedicated upload requires the selected image and a validated reporter result",
  );
  assert.match(String(reporter.if), /steps\.keycloak-image\.outputs\.affected\s*==\s*'true'/u);

  // Reporter success: all four evidence files come from this invocation and a
  // stray file in the evidence directory is not part of the fixed list.
  const clean = executeCase({ gate: sarifReport({ results: [] }) });
  try {
    assert.equal(clean.status, 0, clean.stderr);
    assert.equal(clean.outputs.blocking_evidence, "false");
    const stray = path.join(clean.fixture.evidenceDirectory, "stale-evidence.json");
    fs.writeFileSync(stray, marker);
    const selected = selectUploadFiles(dedicated, {
      repo: clean.fixture.repo,
      runner: clean.fixture.runner,
      includeHidden: true,
    });
    assert.deepEqual(
      selected.map((file) => path.basename(file)).sort(),
      [...outputNames, "keycloak-image-provenance.json"].sort(),
      "successful reporting selects exactly the five fixed current files",
    );
    assert.ok(!selected.includes(stray), "a stray evidence file must not be selected");
    for (const file of selected) {
      const absolute = path.isAbsolute(file) ? file : path.join(clean.fixture.repo, file);
      assert.ok(!fs.readFileSync(absolute, "utf8").includes(marker), `${file} leaked a marker`);
    }
  } finally {
    cleanup(clean);
  }

  // Reporter failure with validated blockers: the failed exclusive write leaves
  // no destination behind, so the retained artifact holds only current evidence.
  const blocked = executeCase({
    all: supportingReport(),
    fixable: supportingReport(),
    gateOutcome: "failure",
    gate: sarifReport({ results: [packageResult("CVE-2026-7301")] }),
    beforeRun: (fixture) => {
      fs.writeFileSync(path.join(fixture.evidenceDirectory, "all-vulnerabilities.json"), marker);
    },
  });
  try {
    assert.equal(blocked.status, 1);
    assert.equal(blocked.outputs.blocking_evidence, "true");
    assert.match(blocked.summary, /Blocking findings reported/u);
    assert.match(blocked.summary, /Reporting error/u);
    assert.equal(
      fs.existsSync(path.join(blocked.fixture.evidenceDirectory, "all-vulnerabilities.json")),
      false,
      "the failed destination must be removed",
    );
    const selected = selectUploadFiles(dedicated, {
      repo: blocked.fixture.repo,
      runner: blocked.fixture.runner,
      includeHidden: true,
    });
    assert.deepEqual(
      selected.map((file) => path.basename(file)).sort(),
      [
        "fixable-vulnerabilities.json",
        "gate-evidence.json",
        "keycloak-image-provenance.json",
        "summary.md",
      ].sort(),
      "validated blocker retention must upload only current evidence",
    );
    for (const file of selected) {
      const absolute = path.isAbsolute(file) ? file : path.join(blocked.fixture.repo, file);
      assert.ok(!fs.readFileSync(absolute, "utf8").includes(marker), `${file} leaked a marker`);
    }
  } finally {
    cleanup(blocked);
  }

  // An unselected image never creates the runner-local evidence directory, so
  // the fixed paths select nothing and no stale file can be published.
  const unaffected = makeFixture();
  fs.rmSync(unaffected.evidenceDirectory, { recursive: true, force: true });
  try {
    assert.deepEqual(
      selectUploadFiles(dedicated, {
        repo: unaffected.repo,
        runner: unaffected.runner,
        includeHidden: true,
      }),
      [],
      "an unselected image must not select evidence",
    );
    assert.equal(dedicated.with["if-no-files-found"], "error");
  } finally {
    fs.rmSync(unaffected.root, { recursive: true, force: true });
  }
});

test("K6 cleanup failure suppresses the dedicated upload", () => {
  const result = executeCase({
    gateOutcome: "failure",
    gate: sarifReport({ results: [packageResult("CVE-2026-7401")] }),
    beforeRun: (fixture) => {
      const destination = path.join(fixture.evidenceDirectory, "all-vulnerabilities.json");
      fs.mkdirSync(destination, { recursive: true });
      fs.writeFileSync(path.join(destination, "stale-marker"), marker);
      fs.chmodSync(destination, 0o500);
    },
  });
  try {
    const destination = path.join(result.fixture.evidenceDirectory, "all-vulnerabilities.json");
    fs.chmodSync(destination, 0o700);
    assert.equal(result.status, 1);
    assert.equal(result.outputs.blocking_evidence, "false");
    assert.ok(fs.existsSync(path.join(destination, "stale-marker")));
    assert.ok(!result.stdout.includes(marker));
    assert.ok(!result.stderr.includes(marker));
    assert.ok(!result.summary.includes(marker));
  } finally {
    fs.chmodSync(path.join(result.fixture.evidenceDirectory, "all-vulnerabilities.json"), 0o700);
    cleanup(result);
  }
});
