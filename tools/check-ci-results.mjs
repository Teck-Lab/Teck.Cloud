import assert from "node:assert/strict";
import path from "node:path";
import { fileURLToPath } from "node:url";

export const selectedJobs = [
  "unit",
  "backend",
  "static",
  "aspire",
  "kubernetes",
  "identity",
  "images",
];
export const requiredJobs = ["scope", "fast", ...selectedJobs];

export function verifyCiResults(results) {
  assert(results && typeof results === "object" && !Array.isArray(results), "Missing CI results");
  assert.deepEqual(
    Object.keys(results).sort(),
    [...requiredJobs].sort(),
    "CI lanes are missing or unexpected",
  );
  for (const name of requiredJobs) {
    const planned = selectedJobs.includes(name) ? results.scope.outputs?.[name] : "true";
    assert(["true", "false"].includes(planned), `Missing CI selection for ${name}`);
    assert.equal(
      results[name]?.result,
      planned === "true" ? "success" : "skipped",
      `Unexpected CI result for ${name}`,
    );
  }
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  verifyCiResults(JSON.parse(process.env.RESULTS ?? "null"));
  console.log("All required CI lanes succeeded.");
}
