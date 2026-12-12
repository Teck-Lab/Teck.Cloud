import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { checkChanges, classifyLicense } from "./check-dependency-licenses.mjs";

const added = (name, license, version = "1.0.0", ecosystem = "nuget") => ({
  change_type: "added",
  ecosystem,
  name,
  version,
  license,
});

test("known restrictive license blocks, including in a required conjunction", () => {
  assert.equal(classifyLicense("GPL-3.0-only"), "deny");
  assert.equal(classifyLicense("MIT AND GPL-3.0-only"), "deny");
  assert.equal(classifyLicense("Proprietary"), "deny");
  assert.equal(classifyLicense("MIT OR GPL-3.0-only"), "allow");
  assert.equal(classifyLicense("GPL-3.0-only OR AGPL-3.0-only"), "deny");
});

test("missing, unfamiliar, and ambiguous license expressions only warn", () => {
  for (const value of [
    null,
    "NOASSERTION",
    "LicenseRef-Private",
    "MIT AND",
    "GPL-2.0-only WITH Classpath-exception-2.0",
  ]) {
    assert.equal(classifyLicense(value), "warn", String(value));
  }
  assert.equal(classifyLicense("MIT AND Apache-2.0"), "allow");
});

test("fee-bearing package terms warn even when source license is approved", () => {
  const findings = checkChanges([
    added("Verify.Xunit", "MIT", "33.0.0"),
    added("FluentAssertions", "MIT", "8.0.0"),
    added("FluentAssertions", "MIT", "7.0.0"),
    { ...added("Verify.Xunit", "MIT", "33.0.0"), change_type: "removed" },
  ]);
  assert.equal(findings.length, 2);
  assert.ok(findings.every(({ level }) => level === "warning"));
});

test("CLI fails on known denied terms but keeps unknowns as warnings", () => {
  const script = fileURLToPath(new URL("./check-dependency-licenses.mjs", import.meta.url));
  const run = (changes) =>
    spawnSync(process.execPath, [script], {
      env: { ...process.env, DEPENDENCY_CHANGES: JSON.stringify(changes) },
      encoding: "utf8",
    });
  const blocked = run([added("Blocked", "SSPL-1.0")]);
  assert.equal(blocked.status, 1, blocked.stderr);
  assert.match(blocked.stdout, /::error::/);
  const unknown = run([added("Unknown", null)]);
  assert.equal(unknown.status, 0, unknown.stderr);
  assert.match(unknown.stdout, /::warning::/);
  const malformed = spawnSync(process.execPath, [script], {
    env: { ...process.env, DEPENDENCY_CHANGES: "{" },
    encoding: "utf8",
  });
  assert.equal(malformed.status, 1);
});
