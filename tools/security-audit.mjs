import { spawnSync } from "node:child_process";
import fs from "node:fs";

const evidence = ".artifacts/security";

export function auditFailure(tool, result) {
  const reason =
    result.error?.message ?? (result.signal ? `signal ${result.signal}` : `exit ${result.status}`);
  const details = [result.stdout, result.stderr].map((s) => s?.trim()).filter(Boolean);
  return [`${tool} failed (${reason}). See ${evidence}/.`, ...details].join("\n");
}

function audit(tool, command, args, output) {
  const result = spawnSync(command, args, { encoding: "utf8", timeout: 180_000 });
  fs.writeFileSync(`${evidence}/${output}`, result.stdout ?? "");
  fs.writeFileSync(`${evidence}/${command}-stderr.txt`, result.stderr ?? "");
  if (result.error || result.status !== 0) {
    console.error(auditFailure(tool, result));
    process.exitCode = 1;
    return;
  }
  console.log(`${tool} passed. See ${evidence}/${output}.`);
}

if (import.meta.main) {
  fs.mkdirSync(evidence, { recursive: true });
  // Force a fresh audit of every locked project, including unchanged transitive packages.
  audit(
    "NuGet locked restore and vulnerability audit",
    "dotnet",
    [
      "restore",
      "Teck.Cloud.slnx",
      "--locked-mode",
      "--force",
      "-p:RequireNuGetAudit=true",
      "-p:NuGetAudit=true",
      "-p:NuGetAuditMode=all",
      "-p:NuGetAuditLevel=low",
      "-warnaserror:NU1900;NU1901;NU1902;NU1903;NU1904;NU1905",
    ],
    "nuget.log",
  );
  audit("Bun vulnerability audit", "bun", ["audit", "--json"], "bun.json");
}
