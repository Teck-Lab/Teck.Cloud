import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
  compareNativeBlocking,
  EvidenceError,
  evaluateKeycloakGate,
} from "./check-keycloak-image.mjs";

const script = fileURLToPath(new URL("./check-keycloak-image.mjs", import.meta.url));
const checkout = "a".repeat(40);
const eventSha = "a".repeat(40);
const prHead = "b".repeat(40);
const prBase = "c".repeat(40);
const imageId = `sha256:${"d".repeat(64)}`;
const diffIds = [`sha256:${"e".repeat(64)}`, `sha256:${"f".repeat(64)}`];
const reportSha256 = "1".repeat(64);
const vulnerabilityManifestSha256 = "2".repeat(64);
const javaManifestSha256 = "3".repeat(64);

function makeMetadata() {
  return {
    ImageID: imageId,
    DiffIDs: [...diffIds],
    ImageConfig: { os: "linux", architecture: "amd64" },
    OS: { Family: "redhat", Name: "9.9" },
  };
}

function makeVulnerability(overrides = {}) {
  return {
    VulnerabilityID: "CVE-2026-0001",
    PkgID: "glibc-2.34-290.el9_9.x86_64",
    PkgName: "glibc",
    InstalledVersion: "2.34-290.el9_9",
    FixedVersion: "2.34-290.el9_9.2",
    Severity: "HIGH",
    Status: "fixed",
    ...overrides,
  };
}

function makeResult(vulnerabilities, overrides = {}) {
  const result = {
    Target: "keycloak:test (redhat 9.9)",
    Class: "os-pkgs",
    Type: "redhat",
    ...overrides,
  };
  if (vulnerabilities !== undefined) result.Vulnerabilities = vulnerabilities;
  return result;
}

function makeReport(vulnerabilities = [], overrides = {}) {
  return {
    SchemaVersion: 2,
    Metadata: makeMetadata(),
    Results: [makeResult(vulnerabilities)],
    ...overrides,
  };
}

function makeEvidence(overrides = {}) {
  return {
    checkout,
    eventSha,
    prHead,
    prBase,
    imageId,
    platform: "linux/amd64",
    reportSha256,
    trivyVersion: "0.76.2",
    policyCommit: null,
    dbSnapshot: {
      vulnerabilityManifestSha256,
      javaManifestSha256,
    },
    ...overrides,
  };
}

function runCli(report, receiptOverrides = {}, options = {}) {
  const directory = mkdtempSync(join(tmpdir(), "keycloak-image-"));
  try {
    const reportPath = join(directory, "report.json");
    const reportText = `${JSON.stringify(report, null, 2)}\n`;
    writeFileSync(reportPath, reportText);
    const receipt = { ...makeEvidence(), ...receiptOverrides };
    if (!Object.hasOwn(receiptOverrides, "reportSha256")) {
      receipt.reportSha256 = createHash("sha256").update(reportText).digest("hex");
    }
    const evidencePath = join(directory, "evidence.json");
    writeFileSync(evidencePath, JSON.stringify(receipt));
    const args = [script, "--report", reportPath, "--evidence", evidencePath];
    if (options.native !== undefined) {
      const nativePath = join(directory, "native.json");
      writeFileSync(nativePath, JSON.stringify(options.native));
      args.push("--native", nativePath);
    }
    if (options.validateOnly === true) args.push("--validate-only");
    const summaryPath = join(directory, "summary.md");
    if (options.summaryPrefix !== undefined) {
      writeFileSync(summaryPath, options.summaryPrefix);
    }
    const result = spawnSync(process.execPath, args, {
      encoding: "utf8",
      env: { ...process.env, GITHUB_STEP_SUMMARY: summaryPath },
    });
    return {
      status: result.status,
      stdout: result.stdout,
      stderr: result.stderr,
      summary: existsSync(summaryPath) ? readFileSync(summaryPath, "utf8") : "",
    };
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
}

test("classifies blocking, no-fix, and other findings", () => {
  const report = makeReport([
    makeVulnerability(),
    makeVulnerability({
      VulnerabilityID: "CVE-2026-0002",
      PkgID: "glibc-common-2.34-290.el9_9.x86_64",
      PkgName: "glibc-common",
      Status: "affected",
      FixedVersion: undefined,
    }),
    makeVulnerability({
      VulnerabilityID: "CVE-2026-0003",
      PkgID: "glibc-langpack-en-2.34-290.el9_9.x86_64",
      PkgName: "glibc-langpack-en",
      Severity: "CRITICAL",
      Status: "under_investigation",
      FixedVersion: "",
    }),
    makeVulnerability({
      VulnerabilityID: "CVE-2026-0004",
      PkgID: "openssl-1.0.x86_64",
      PkgName: "openssl",
      Severity: "LOW",
    }),
    makeVulnerability({
      VulnerabilityID: "CVE-2026-0005",
      PkgID: "libcap-2.0.x86_64",
      PkgName: "libcap",
      Severity: "MEDIUM",
      Status: "will_not_fix",
      FixedVersion: undefined,
    }),
    makeVulnerability({
      VulnerabilityID: "CVE-2026-0006",
      PkgID: "bash-5.1.x86_64",
      PkgName: "bash",
      Status: "will_not_fix",
    }),
  ]);
  const result = evaluateKeycloakGate({ report, image: makeEvidence() });
  assert.deepEqual(
    result.blocking.map((row) => row.vulnerabilityId),
    ["CVE-2026-0001"],
  );
  assert.deepEqual(
    result.noPublishedFix.map((row) => row.vulnerabilityId),
    ["CVE-2026-0002", "CVE-2026-0003"],
  );
  assert.deepEqual(
    result.other.map((row) => row.vulnerabilityId),
    ["CVE-2026-0004", "CVE-2026-0005", "CVE-2026-0006"],
  );
  assert.deepEqual(result.exceptions, []);
  assert.deepEqual(Object.keys(result.blocking[0]).sort(), [
    "class",
    "fixedVersion",
    "installedVersion",
    "packageName",
    "severity",
    "status",
    "target",
    "type",
    "vulnerabilityId",
  ]);
  assert.equal(result.blocking[0].class, "os-pkgs");
  assert.equal(result.blocking[0].status, "fixed");
  assert.equal(result.blocking[0].fixedVersion, "2.34-290.el9_9.2");
});

test("accepts a bare report ImageID only when the prefixed value matches the receipt", () => {
  const report = makeReport([]);
  report.Metadata.ImageID = "d".repeat(64);
  assert.doesNotThrow(() => evaluateKeycloakGate({ report, image: makeEvidence() }));
  report.Metadata.ImageID = "9".repeat(64);
  assert.throws(() => evaluateKeycloakGate({ report, image: makeEvidence() }), EvidenceError);
});

test("rejects every metadata binding failure", () => {
  const cases = [
    (report) => {
      report.Metadata.ImageID = `sha256:${"9".repeat(64)}`;
    },
    (report) => {
      report.Metadata.DiffIDs = [];
    },
    (report) => {
      report.Metadata.DiffIDs = ["sha256:abc"];
    },
    (report) => {
      report.Metadata.DiffIDs = "sha256:abc";
    },
    (report) => {
      report.Metadata.ImageConfig.os = "windows";
    },
    (report) => {
      report.Metadata.ImageConfig.architecture = "arm64";
    },
    (report) => {
      report.Metadata.OS.Family = " ";
    },
    (report) => {
      report.Metadata.OS.Name = "";
    },
    (report) => {
      report.Metadata.OS = undefined;
    },
    (report) => {
      report.Metadata = undefined;
    },
  ];
  for (const mutate of cases) {
    const report = makeReport([]);
    mutate(report);
    assert.throws(() => evaluateKeycloakGate({ report, image: makeEvidence() }), EvidenceError);
  }
});

test("rejects evidence platform and image identity that do not match the report", () => {
  for (const image of [
    makeEvidence({ platform: "linux/arm64" }),
    makeEvidence({ imageId: `sha256:${"9".repeat(64)}` }),
  ]) {
    assert.throws(() => evaluateKeycloakGate({ report: makeReport([]), image }), EvidenceError);
  }
});

test("rejects an evidence receipt with missing, extra, or malformed fields", () => {
  const cases = [
    (evidence) => {
      delete evidence.checkout;
    },
    (evidence) => {
      evidence.unexpected = true;
    },
    (evidence) => {
      evidence.dbSnapshot.extra = vulnerabilityManifestSha256;
    },
    (evidence) => {
      delete evidence.dbSnapshot.javaManifestSha256;
    },
    (evidence) => {
      evidence.dbSnapshot.vulnerabilityManifestSha256 = "ABC";
    },
    (evidence) => {
      evidence.eventSha = "b".repeat(40);
    },
    (evidence) => {
      evidence.prBase = null;
    },
    (evidence) => {
      evidence.prHead = "short";
    },
    (evidence) => {
      evidence.platform = "linux";
    },
    (evidence) => {
      evidence.imageId = "sha256:short";
    },
    (evidence) => {
      evidence.reportSha256 = "1".repeat(63);
    },
    (evidence) => {
      evidence.trivyVersion = "0.75.0";
    },
    (evidence) => {
      evidence.policyCommit = "main";
    },
  ];
  for (const mutate of cases) {
    const image = makeEvidence();
    mutate(image);
    assert.throws(() => evaluateKeycloakGate({ report: makeReport([]), image }), EvidenceError);
  }
});

test("accepts a 40-hex policy commit and null pull request metadata", () => {
  const image = makeEvidence({
    policyCommit: "4".repeat(40),
    prHead: null,
    prBase: null,
  });
  assert.doesNotThrow(() => evaluateKeycloakGate({ report: makeReport([]), image }));
});

test("rejects duplicate finding identities", () => {
  const report = makeReport([makeVulnerability(), makeVulnerability()]);
  assert.throws(
    () => evaluateKeycloakGate({ report, image: makeEvidence() }),
    /duplicate finding identities/u,
  );
});

test("rejects fixed high severity findings without a fixed version", () => {
  for (const overrides of [{ FixedVersion: "" }, { FixedVersion: undefined }]) {
    const report = makeReport([makeVulnerability(overrides)]);
    assert.throws(
      () => evaluateKeycloakGate({ report, image: makeEvidence() }),
      /missing a fixed version/u,
    );
  }
});

test("rejects unknown status and severity spellings", () => {
  for (const vulnerability of [
    makeVulnerability({ Status: "open" }),
    makeVulnerability({ Severity: "SEVERE" }),
  ]) {
    const report = makeReport([vulnerability]);
    assert.throws(() => evaluateKeycloakGate({ report, image: makeEvidence() }), EvidenceError);
  }
});

test("treats absent, null, and empty status as unknown", () => {
  for (const status of [undefined, null, ""]) {
    const report = makeReport([
      makeVulnerability({
        Severity: "CRITICAL",
        FixedVersion: undefined,
        Status: status,
      }),
    ]);
    const result = evaluateKeycloakGate({ report, image: makeEvidence() });
    assert.equal(result.noPublishedFix.length, 1);
    assert.equal(result.noPublishedFix[0].status, "unknown");
  }
});

test("rejects secret scanner output and secret-shaped fields", () => {
  for (const report of [
    makeReport([], { Secrets: [] }),
    makeReport([makeVulnerability({ SecretValue: "redacted" })]),
    makeReport([], { Results: [makeResult([], { Class: "secret", Type: "secret" })] }),
  ]) {
    assert.throws(() => evaluateKeycloakGate({ report, image: makeEvidence() }), EvidenceError);
  }
});

test("rejects missing results, malformed findings, and reports without OS targets", () => {
  for (const report of [
    makeReport([], { Results: undefined }),
    makeReport([], { Results: [] }),
    makeReport([], { Results: null }),
    makeReport([], { Results: [makeResult("not-an-array")] }),
    makeReport([], { Results: [makeResult([], { Target: "" })] }),
    makeReport([], { Results: [makeResult([], { Class: "misc" })] }),
    makeReport([], { Results: [makeResult([], { Type: "" })] }),
    makeReport([], {
      Results: [makeResult([], { Class: "lang-pkgs", Type: "node-pkg" })],
    }),
  ]) {
    assert.throws(() => evaluateKeycloakGate({ report, image: makeEvidence() }), EvidenceError);
  }
});

test("accepts absent vulnerabilities as zero findings for a valid target", () => {
  const report = makeReport([], { Results: [makeResult(undefined)] });
  const result = evaluateKeycloakGate({ report, image: makeEvidence() });
  assert.deepEqual(result, {
    blocking: [],
    noPublishedFix: [],
    exceptions: [],
    other: [],
  });
});

test("classifies OS and language package findings together", () => {
  const report = makeReport([], {
    Results: [
      makeResult([makeVulnerability()]),
      makeResult(
        [
          makeVulnerability({
            VulnerabilityID: "CVE-2026-0007",
            PkgID: "lodash@4.17.20",
            PkgName: "lodash",
            InstalledVersion: "4.17.20",
            FixedVersion: "4.17.21",
          }),
        ],
        { Target: "app/package-lock.json", Class: "lang-pkgs", Type: "npm" },
      ),
    ],
  });
  const result = evaluateKeycloakGate({ report, image: makeEvidence() });
  assert.deepEqual(
    result.blocking.map((row) => [row.vulnerabilityId, row.class, row.type]),
    [
      ["CVE-2026-0001", "os-pkgs", "redhat"],
      ["CVE-2026-0007", "lang-pkgs", "npm"],
    ],
  );
});

test("compares native blocking rows by exact multiset identity", () => {
  const clean = compareNativeBlocking({ report: makeReport([]), native: makeReport([]) });
  assert.deepEqual(clean, { matches: true, expected: [], actual: [] });

  const report = makeReport([
    makeVulnerability(),
    makeVulnerability({
      VulnerabilityID: "CVE-2026-0002",
      PkgID: "glibc-common-2.34-290.el9_9.x86_64",
      PkgName: "glibc-common",
      Status: "affected",
      FixedVersion: undefined,
    }),
  ]);
  const native = makeReport([makeVulnerability()]);
  const comparison = compareNativeBlocking({ report, native });
  assert.deepEqual(comparison, {
    matches: true,
    expected: [
      "keycloak:test (redhat 9.9)|os-pkgs|redhat|CVE-2026-0001|glibc-2.34-290.el9_9.x86_64|glibc||2.34-290.el9_9|2.34-290.el9_9.2",
    ],
    actual: [
      "keycloak:test (redhat 9.9)|os-pkgs|redhat|CVE-2026-0001|glibc-2.34-290.el9_9.x86_64|glibc||2.34-290.el9_9|2.34-290.el9_9.2",
    ],
  });
});

test("detects native blocking rows that are missing or additional", () => {
  const report = makeReport([makeVulnerability()]);
  const emptyNative = makeReport([]);
  const missing = compareNativeBlocking({ report, native: emptyNative });
  assert.equal(missing.matches, false);
  assert.equal(missing.expected.length, 1);
  assert.deepEqual(missing.actual, []);

  const extraNative = makeReport([
    makeVulnerability(),
    makeVulnerability({
      VulnerabilityID: "CVE-2026-0008",
      PkgID: "openssl-1.0.x86_64",
      PkgName: "openssl",
    }),
  ]);
  const extra = compareNativeBlocking({ report, native: extraNative });
  assert.equal(extra.matches, false);
  assert.equal(extra.actual.length, 2);
});

test("detects a native row the classifier would not call blocking", () => {
  const row = makeVulnerability({ Status: "will_not_fix", FixedVersion: "9.9.9" });
  const comparison = compareNativeBlocking({
    report: makeReport([row]),
    native: makeReport([row]),
  });
  assert.equal(comparison.matches, false);
  assert.deepEqual(comparison.expected, []);
  assert.equal(comparison.actual.length, 1);
});

test("rejects an invalid or foreign native report", () => {
  const report = makeReport([makeVulnerability()]);
  const schemaOne = makeReport([makeVulnerability()], { SchemaVersion: 1 });
  assert.throws(() => compareNativeBlocking({ report, native: schemaOne }), EvidenceError);

  const noResults = makeReport([makeVulnerability()], { Results: undefined });
  assert.throws(() => compareNativeBlocking({ report, native: noResults }), EvidenceError);

  const foreign = makeReport([makeVulnerability()]);
  foreign.Metadata.ImageID = `sha256:${"9".repeat(64)}`;
  assert.throws(() => compareNativeBlocking({ report, native: foreign }), EvidenceError);

  const foreignLayers = makeReport([makeVulnerability()]);
  foreignLayers.Metadata.DiffIDs = [`sha256:${"9".repeat(64)}`];
  assert.throws(() => compareNativeBlocking({ report, native: foreignLayers }), EvidenceError);
});

test("CLI exits 0 and writes the exact summary headings for a clean report", () => {
  const run = runCli(makeReport([]));
  assert.equal(run.status, 0, run.stderr);
  for (const heading of [
    "### Blocking findings",
    "### No published package fix",
    "### Approved vendor-image exceptions",
    "### Other findings (see full report)",
  ]) {
    assert.ok(run.stdout.includes(heading), heading);
    assert.ok(run.summary.includes(heading), heading);
  }
  assert.match(run.summary, /### Blocking findings\ncount=0/u);
});

test("CLI exits 1 for blocking findings and still writes the summary", () => {
  const run = runCli(makeReport([makeVulnerability()]));
  assert.equal(run.status, 1, run.stderr);
  assert.match(
    run.stdout,
    /### Blocking findings\ncount=1\n- CVE-2026-0001 glibc 2\.34-290\.el9_9 -> 2\.34-290\.el9_9\.2 \(HIGH, fixed\)/u,
  );
  assert.match(run.summary, /### Blocking findings\ncount=1/u);
  assert.match(run.summary, /### No published package fix\ncount=0/u);
});

test("CLI exits 0 while reporting findings without a published fix", () => {
  const run = runCli(
    makeReport([
      makeVulnerability({
        Status: "affected",
        FixedVersion: undefined,
      }),
    ]),
  );
  assert.equal(run.status, 0, run.stderr);
  assert.match(run.summary, /### No published package fix\ncount=1/u);
  assert.match(run.summary, /### Blocking findings\ncount=0/u);
});

test("CLI appends to an existing step summary", () => {
  const run = runCli(makeReport([]), {}, { summaryPrefix: "existing line" });
  assert.equal(run.status, 0, run.stderr);
  assert.ok(run.summary.startsWith("existing line\n### Blocking findings"));
});

test("CLI exits 2 with a bounded first line and summary section on malformed input", () => {
  const directory = mkdtempSync(join(tmpdir(), "keycloak-image-"));
  try {
    const reportPath = join(directory, "report.json");
    writeFileSync(reportPath, "{");
    const evidencePath = join(directory, "evidence.json");
    writeFileSync(evidencePath, JSON.stringify(makeEvidence()));
    const summaryPath = join(directory, "summary.md");
    const result = spawnSync(
      process.execPath,
      [script, "--report", reportPath, "--evidence", evidencePath],
      {
        encoding: "utf8",
        env: { ...process.env, GITHUB_STEP_SUMMARY: summaryPath },
      },
    );
    assert.equal(result.status, 2);
    assert.equal(
      result.stdout.split("\n")[0],
      "Keycloak vulnerability evidence invalid or unavailable: vulnerability report is not valid JSON",
    );
    const summary = readFileSync(summaryPath, "utf8");
    assert.match(summary, /### Keycloak vulnerability evidence invalid or unavailable/u);
    assert.match(summary, /vulnerability report is not valid JSON/u);
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
});

test("CLI exits 2 on evidence mismatch, hash mismatch, and native mismatch", () => {
  const evidenceMismatch = runCli(makeReport([]), { trivyVersion: "0.75.0" });
  assert.equal(evidenceMismatch.status, 2);
  assert.equal(
    evidenceMismatch.stdout.split("\n")[0],
    "Keycloak vulnerability evidence invalid or unavailable: evidence scanner version is not the pinned version",
  );

  const hashMismatch = runCli(makeReport([]), { reportSha256: "0".repeat(64) });
  assert.equal(hashMismatch.status, 2);
  assert.equal(
    hashMismatch.stdout.split("\n")[0],
    "Keycloak vulnerability evidence invalid or unavailable: report hash does not match the evidence receipt",
  );

  const nativeMismatch = runCli(makeReport([makeVulnerability()]), {}, { native: makeReport([]) });
  assert.equal(nativeMismatch.status, 2);
  assert.match(
    nativeMismatch.stdout.split("\n")[0],
    /^Keycloak vulnerability evidence invalid or unavailable: native blocking findings do not match/u,
  );
  assert.match(nativeMismatch.summary, /native blocking findings do not match/u);
});

test("validate-only exits 0 for valid blocking evidence without writing a summary", () => {
  const result = runCli(
    makeReport([makeVulnerability()]),
    {},
    { native: makeReport([makeVulnerability()]), validateOnly: true },
  );
  assert.equal(result.status, 0, result.stderr);
  assert.equal(result.stdout, "Keycloak vulnerability evidence validation PASS\n");
  assert.equal(result.summary, "");
});

test("validate-only fails closed without writing a summary", () => {
  const hashMismatch = runCli(
    makeReport([makeVulnerability()]),
    { reportSha256: "0".repeat(64) },
    { validateOnly: true },
  );
  assert.equal(hashMismatch.status, 2);
  assert.equal(hashMismatch.summary, "");

  const nativeMismatch = runCli(
    makeReport([makeVulnerability()]),
    {},
    { native: makeReport([]), validateOnly: true },
  );
  assert.equal(nativeMismatch.status, 2);
  assert.equal(nativeMismatch.summary, "");
});

test("CLI exits 2 when required arguments are missing", () => {
  const result = spawnSync(process.execPath, [script], {
    encoding: "utf8",
    env: { ...process.env, GITHUB_STEP_SUMMARY: "" },
  });
  assert.equal(result.status, 2);
  assert.equal(
    result.stdout.split("\n")[0],
    "Keycloak vulnerability evidence invalid or unavailable: report and evidence paths are required",
  );
});

test("accepts Trivy layer objects and string layer values", () => {
  const diffId = diffIds[0];
  for (const layer of [
    { DiffID: diffId, Digest: `sha256:${"9".repeat(64)}` },
    { DiffID: diffId },
    {},
    diffId,
  ]) {
    const report = makeReport([makeVulnerability({ Layer: layer })]);
    assert.doesNotThrow(() => evaluateKeycloakGate({ report, image: makeEvidence() }));
  }
  for (const layer of [42, { DiffID: "not-a-digest" }, { Unexpected: diffId }]) {
    const report = makeReport([makeVulnerability({ Layer: layer })]);
    assert.throws(() => evaluateKeycloakGate({ report, image: makeEvidence() }), EvidenceError);
  }
});
