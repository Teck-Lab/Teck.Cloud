import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import test from "node:test";
import { auditFailure } from "./security-audit.mjs";

test("a feed failure on stdout survives empty stderr", () => {
  const message = auditFailure("NuGet", {
    status: 1,
    stdout: "error: 500 (Operation could not be completed within the specified time.)",
    stderr: "",
  });
  assert.match(message, /NuGet failed \(exit 1\)/u);
  assert.match(message, /500 \(Operation could not be completed/u);
});

test("an advisory and its diagnostic survive separate output streams", () => {
  const message = auditFailure("Bun", {
    status: 1,
    stdout: '{"package":"example","severity":"high","advisory":"GHSA-example"}',
    stderr: "One vulnerable dependency",
  });
  assert.match(message, /example.*high.*GHSA-example/u);
  assert.match(message, /One vulnerable dependency/u);
});

test("the security gate rejects a partial project audit", () => {
  const result = spawnSync(
    "dotnet",
    [
      "msbuild",
      "Directory.Solution.targets",
      "-target:VerifyNuGetAudit",
      "-p:RequireNuGetAudit=true",
      "-p:RestoreProjectCount=2",
      "-p:RestoreProjectsAuditedCount=1",
    ],
    { encoding: "utf8", timeout: 60_000 },
  );
  assert.ifError(result.error);
  assert.equal(result.status, 1);
  assert.match(result.stdout, /NuGet audited 1 of 2 projects/u);
});
