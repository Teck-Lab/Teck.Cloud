import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

export const commerceResult = fileURLToPath(
  new URL(
    "../tests/e2e/web/Commerce.E2ETests/TestResults/commerce-e2e-result.json",
    import.meta.url,
  ),
);

function exactKeys(value, keys) {
  return (
    value !== null &&
    typeof value === "object" &&
    Object.keys(value).length === keys.length &&
    keys.every((key) => Object.hasOwn(value, key))
  );
}

export function verifyCommerceResult(file = commerceResult, env = process.env) {
  const result = JSON.parse(readFileSync(file, "utf8"));
  const run =
    env.COMMERCE_E2E_RUN_ID ??
    (env.GITHUB_RUN_ID && `${env.GITHUB_RUN_ID}-${env.GITHUB_RUN_ATTEMPT}`);
  const fields = [
    "schemaVersion",
    "runId",
    "startedAt",
    "finishedAt",
    "total",
    "passed",
    "failed",
    "skipped",
    "cases",
  ];
  if (env.GITHUB_SHA) fields.push("checkoutSha");
  if (
    !exactKeys(result, fields) ||
    result.schemaVersion !== 1 ||
    !run ||
    result.runId !== run ||
    (env.GITHUB_SHA && result.checkoutSha !== env.GITHUB_SHA) ||
    typeof result.startedAt !== "string" ||
    typeof result.finishedAt !== "string" ||
    !(Date.parse(result.finishedAt) >= Date.parse(result.startedAt)) ||
    result.total !== 2 ||
    result.passed !== 2 ||
    result.failed !== 0 ||
    result.skipped !== 0 ||
    !Array.isArray(result.cases) ||
    result.cases.length !== 2
  ) {
    throw new Error("Missing, stale or incomplete Commerce acceptance");
  }
  const tiers = new Set(["shared", "dedicated"]);
  const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/;
  for (const item of result.cases) {
    if (
      !exactKeys(item, ["name", "tier", "status", "durationMs", "correlation"]) ||
      typeof item.correlation !== "string" ||
      !uuid.test(item.correlation) ||
      !tiers.delete(item.name) ||
      item.name !== item.tier ||
      item.status !== "passed" ||
      !Number.isSafeInteger(item.durationMs) ||
      item.durationMs < 0
    ) {
      throw new Error("Invalid Commerce tier result");
    }
  }
  if (result.cases[0].correlation === result.cases[1].correlation) {
    throw new Error("Duplicate Commerce correlation");
  }
  return result;
}

if (import.meta.main) {
  try {
    verifyCommerceResult();
    console.log("Commerce executed 2: shared passed, dedicated passed");
  } catch {
    console.error("Commerce acceptance missing, invalid or stale");
    process.exitCode = 1;
  }
}
