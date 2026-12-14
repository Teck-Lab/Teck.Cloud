import { spawnSync } from "node:child_process";
import { appendFileSync, lstatSync, readdirSync, readFileSync, writeFileSync } from "node:fs";
import { isAbsolute, join } from "node:path";
import { fileURLToPath } from "node:url";

const imageId = /^sha256:[0-9a-f]{64}$/;
const staticKeys = ["static-dynamic", "static-static"];
const aspireKeys = ["aspire-foundation", "aspire-identity"];
const expectation = "aspire-expected.json";

// Only controlled messages may reach the job log, never raw input, paths or child diagnostics.
class ProofError extends Error {}

function check(condition, message) {
  if (!condition) throw new ProofError(message);
}

function readRecord(directory, name) {
  const path = join(directory, name);
  const stat = lstatSync(path);
  check(stat.isFile() && stat.size <= 256, "Invalid Keycloak proof file.");
  return readFileSync(path, "utf8");
}

function inspect(command, args) {
  const result = spawnSync(command, args, {
    cwd: fileURLToPath(new URL("../", import.meta.url)),
    encoding: "utf8",
    shell: false,
    timeout: 10_000,
    killSignal: "SIGKILL",
  });
  check(!result.error && result.status === 0, "Keycloak image lookup failed.");
  return result.stdout;
}

function activate(download, directory, envFile) {
  check(readdirSync(directory).length === 0, "Keycloak proof directory must be empty.");
  const sidecar = readRecord(download, "keycloak.image-id");
  check(/^sha256:[0-9a-f]{64}\n$/.test(sidecar), "Invalid Keycloak producer ID sidecar.");
  const descriptor = "src/aspire/Teck.Cloud.AppHost/Identity/runtime.json";
  const tag = inspect("jq", ["-er", ".image", descriptor]);
  check(/^[a-z0-9][a-z0-9._/:-]*\n$/.test(tag), "Invalid Keycloak image reference.");
  const loaded = inspect("docker", ["image", "inspect", "--format", "{{.Id}}", tag.slice(0, -1)]);
  check(loaded === sidecar, "Loaded Keycloak image does not match the producer ID.");
  const id = loaded.slice(0, -1);
  appendFileSync(
    envFile,
    `TECK_CI_KEYCLOAK_PREBUILT=1\nTECK_CI_KEYCLOAK_IMAGE_ID=${id}\nTECK_CI_KEYCLOAK_PROOF_DIR=${directory}\n`,
  );
  console.log(`Keycloak loaded image ID: ${id}`);
}

function expectAspire(directory, identityOnly) {
  check(identityOnly === "true" || identityOnly === "false", "Invalid IDENTITY_ONLY.");
  const projects = JSON.parse(readFileSync(0, "utf8"));
  check(
    Array.isArray(projects) &&
      projects.length > 0 &&
      projects.every((name) => typeof name === "string" && name && name.trim() === name) &&
      new Set(projects).size === projects.length,
    "Expected a nonempty distinct list of affected projects.",
  );
  const keys = [];
  if (projects.includes("Identity.E2ETests")) keys.push("aspire-identity");
  else check(identityOnly === "false", "Identity-only selection requires Identity.E2ETests.");
  if (identityOnly === "false" && projects.includes("Redis.Sentinel.E2ETests")) {
    keys.push("aspire-foundation");
  }
  writeFileSync(join(directory, expectation), `${JSON.stringify(keys.sort())}\n`, { flag: "wx" });
}

function expectedAspire(directory) {
  const record = readRecord(directory, expectation);
  const keys = JSON.parse(record);
  check(Array.isArray(keys), "Invalid Keycloak Aspire expectation.");
  const canonical = aspireKeys.filter((key) => keys.includes(key));
  check(record === `${JSON.stringify(canonical)}\n`, "Invalid Keycloak Aspire expectation.");
  return canonical;
}

function verify(directory, lane) {
  check(lane === "static" || lane === "aspire", "Expected static or aspire.");
  const expected = process.env.TECK_CI_KEYCLOAK_IMAGE_ID;
  check(imageId.test(expected), "Invalid expected Keycloak image ID.");
  const keys = lane === "static" ? staticKeys : expectedAspire(directory);
  const missing = new Set(keys);
  const containers = new Set();
  const summaries = [];
  let resolved = false;
  for (const name of readdirSync(directory)) {
    if (lane === "aspire" && name === expectation) continue;
    if (/^resolver-[1-9][0-9]*\.txt$/.test(name)) {
      check(readRecord(directory, name) === `${expected}\n`, "Invalid Keycloak resolver receipt.");
      resolved = true;
      continue;
    }
    const key = keys.find((candidate) => name === `completed-${candidate}.txt`);
    check(key && missing.delete(key), "Unexpected Keycloak proof file.");
    const receipt = readRecord(directory, name);
    const container = receipt.slice(0, 64);
    check(
      /^[0-9a-f]{64}$/.test(container) && receipt === `${container} ${expected}\n`,
      `Invalid Keycloak completion for ${key}.`,
    );
    check(!containers.has(container), `Reused Keycloak container for ${key}.`);
    containers.add(container);
    summaries.push(`Keycloak verified ${key}: container ${container}, image ${expected}`);
  }
  check(resolved, "Missing Keycloak resolver receipt.");
  check(!missing.size, `Missing Keycloak completion: ${[...missing].join(", ")}.`);
  console.log(`Keycloak expected consumers: ${JSON.stringify(keys)}`);
  if (!keys.length) {
    console.log("Keycloak runtime proof: not applicable (no selected Keycloak-bearing project)");
  }
  for (const summary of summaries) console.log(summary);
}

try {
  const [command, ...args] = process.argv.slice(2);
  check(
    args.length === (command === "activate" ? 3 : 2) &&
      args.every((value) => value && !/[\r\n]/.test(value)),
    "Invalid Keycloak proof arguments.",
  );
  const directory = command === "activate" ? args[1] : args[0];
  check(isAbsolute(directory), "Expected an absolute Keycloak proof directory.");
  if (command === "activate") activate(...args);
  else if (command === "expect-aspire") expectAspire(...args);
  else if (command === "verify") verify(...args);
  else throw new ProofError("Unknown Keycloak proof command.");
} catch (error) {
  console.error(
    error instanceof ProofError ? error.message : "Cannot read or write Keycloak proof.",
  );
  process.exitCode = 1;
}
