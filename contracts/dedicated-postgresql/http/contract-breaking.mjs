import { spawnSync } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";

// Main CI selected the last successful baseline 39e4814, whose historical
// document references these two examples without defining them. Restore only
// the #172 synthetic examples for that immutable blob; every other baseline
// keeps the native breaking-files comparison.
export const HISTORICAL_BLOB = "2a350a0bd95db1a256bd133f24b4c2651e925f72";
const CANONICAL_SPEC = "contracts/dedicated-postgresql/http/v1/openapi.yaml";
const RESTORED_EXAMPLES = `    MigrationProgress:
      value:
        operationId: "op_migration_demo"
        orderId: "ord_demo_02"
        revision: "12"
        status: "needsAttention"
        phase: "copy"
        requiredStepCount: 10
        succeededStepCount: 3
        failedStepCount: 1
        steps:
          - { stepId: copy-schema, status: succeeded }
          - { stepId: copy-data, status: succeeded }
          - { stepId: validate-source, status: succeeded }
          - { stepId: validate-target, status: failed, failedCode: TARGET_VALIDATION_FAILED }
          - { stepId: prepare-cutover, status: pending }
          - { stepId: pause-writes, status: pending }
          - { stepId: final-copy, status: pending }
          - { stepId: switch-endpoint, status: pending }
          - { stepId: verify-cutover, status: pending }
          - { stepId: resume-writes, status: pending }
        createdAt: "2026-11-20T12:00:00Z"
        updatedAt: "2026-11-20T12:03:00Z"
    OperationComplete:
      value:
        operationId: "op_provision_demo"
        orderId: "ord_demo_03"
        revision: "9007199254740993"
        status: "complete"
        phase: "provisioning"
        requiredStepCount: 4
        succeededStepCount: 4
        failedStepCount: 0
        steps:
          - { stepId: reserve-placement, status: succeeded }
          - { stepId: create-storage, status: succeeded }
          - { stepId: create-database, status: succeeded }
          - { stepId: verify-endpoint, status: succeeded }
        createdAt: "2026-11-20T12:00:00Z"
        updatedAt: "2026-11-20T12:04:00Z"
`;

export function restoreHistoricalDocument(document) {
  const marker = "\n  examples:\n    PaymentPendingOrder:\n";
  const start = document.indexOf(marker);
  if (start === -1 || start !== document.lastIndexOf(marker)) {
    throw new Error(
      "The known historical PostgreSQL document no longer has one components.examples anchor",
    );
  }
  const insertion = start + "\n  examples:\n".length;
  return document.slice(0, insertion) + RESTORED_EXAMPLES + document.slice(insertion);
}

const oasdiff = fileURLToPath(
  new URL("../../../node_modules/@oasdiff/oasdiff/bin/oasdiff.js", import.meta.url),
);

function git(args, input) {
  return spawnSync("git", args, { encoding: "utf8", input, maxBuffer: 16 * 1024 * 1024 });
}

function historicalBlob(base) {
  if (!base) return undefined;
  const result = git(["rev-parse", "--verify", "--quiet", `${base}:${CANONICAL_SPEC}`]);
  if (result.status !== 0) return undefined;
  return result.stdout.trim();
}

function runOasdiff(args, input) {
  const result = spawnSync(process.execPath, [oasdiff, ...args], {
    encoding: "utf8",
    input,
    stdio: input === undefined ? "inherit" : ["pipe", "inherit", "inherit"],
  });
  if (result.error) {
    console.error(`contract-breaking: ${result.error.message}`);
    process.exitCode = 1;
    return;
  }
  if (result.signal) {
    process.kill(process.pid, result.signal);
    return;
  }
  process.exitCode = result.status ?? 1;
}

function main(specs = process.argv.slice(2)) {
  if (specs.length === 0) {
    console.error("contract-breaking: expected at least one OpenAPI specification path");
    process.exitCode = 1;
    return;
  }
  const base = process.env.NX_BASE;
  const historical =
    specs.length === 1 &&
    path.resolve(specs[0]) === path.resolve(CANONICAL_SPEC) &&
    historicalBlob(base) === HISTORICAL_BLOB;
  if (historical) {
    const result = git(["cat-file", "blob", HISTORICAL_BLOB]);
    if (result.status !== 0) {
      console.error(`contract-breaking: unable to read historical blob ${HISTORICAL_BLOB}`);
      process.exitCode = 1;
      return;
    }
    let repaired;
    try {
      repaired = restoreHistoricalDocument(result.stdout);
    } catch (error) {
      console.error(`contract-breaking: ${error.message}`);
      process.exitCode = 1;
      return;
    }
    runOasdiff(
      ["breaking", "--allow-external-refs=false", "--fail-on", "WARN", "-", specs[0]],
      repaired,
    );
    return;
  }
  runOasdiff([
    "breaking-files",
    "--base",
    base ?? "",
    "--allow-external-refs=false",
    "--fail-on",
    "WARN",
    ...specs,
  ]);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main();
}
