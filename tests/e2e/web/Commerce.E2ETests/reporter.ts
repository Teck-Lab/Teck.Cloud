import { renameSync, writeFileSync } from "node:fs";
import type {
  FullResult,
  Reporter,
  TestCase,
  TestResult,
  TestStep,
} from "@playwright/test/reporter";

// Both the launcher and the Playwright worker validate the private channel before use.
export const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/;

type TierIds = Record<"shared" | "dedicated", string>;

function exactKeys(value: unknown, keys: string[]) {
  return (
    value !== null &&
    typeof value === "object" &&
    Object.keys(value).length === keys.length &&
    keys.every((key) => Object.hasOwn(value, key))
  );
}

function tierIds(value: TierIds) {
  return (
    exactKeys(value, ["shared", "dedicated"]) &&
    typeof value.shared === "string" &&
    uuid.test(value.shared) &&
    typeof value.dedicated === "string" &&
    uuid.test(value.dedicated) &&
    value.shared !== value.dedicated
  );
}

function fixtureOrigin(value: string, protocol: "http:" | "https:") {
  if (typeof value !== "string") return false;
  const url = URL.parse(value);
  return (
    url !== null &&
    url.origin === value &&
    url.protocol === protocol &&
    url.hostname === "127.0.0.1" &&
    Number(url.port) > 0 &&
    Number(url.port) <= 65535
  );
}

export function parseControlOrigin(value: string) {
  const origin = value.endsWith("/") ? value.slice(0, -1) : value;
  if (!fixtureOrigin(origin, "http:")) throw new Error("Unsafe fixture control origin");
  return origin;
}

export function parseDiscovery(raw: string) {
  const data: {
    storefront: string;
    admin: string;
    keycloak: string;
    payment: string;
    tenants: TierIds;
    placements: TierIds;
  } = JSON.parse(raw);
  if (
    !exactKeys(data, ["storefront", "admin", "keycloak", "payment", "tenants", "placements"]) ||
    !fixtureOrigin(data.storefront, "http:") ||
    !fixtureOrigin(data.admin, "http:") ||
    !fixtureOrigin(data.keycloak, "https:") ||
    !fixtureOrigin(data.payment, "https:") ||
    !tierIds(data.tenants) ||
    !tierIds(data.placements)
  ) {
    throw new Error("Invalid private Commerce discovery snapshot");
  }
  return data;
}

export default class CommerceReporter implements Reporter {
  private readonly cases: {
    name: string;
    tier: string;
    status: string;
    durationMs: number;
    correlation: string;
  }[] = [];
  private readonly startedAt = new Date().toISOString();
  private errors = 0;

  printsToStdio() {
    return true;
  }
  onError() {
    this.errors++;
  }
  onStepEnd(test: TestCase, _result: TestResult, step: TestStep) {
    if (
      step.category === "test.step" &&
      /^(shared|dedicated)$/.test(test.title) &&
      /^[a-z ]{1,48}$/.test(step.title)
    ) {
      console.log(`Commerce ${test.title}: ${step.title} ${step.error ? "failed" : "complete"}`);
    }
  }
  onTestEnd(test: TestCase, result: TestResult) {
    const name = test.title === "shared" || test.title === "dedicated" ? test.title : "unexpected";
    const order = result.annotations.find((a) => a.type === "commerce-correlation")?.description;
    const correlation = typeof order === "string" && uuid.test(order) ? order : "unavailable";
    let status = test.expectedStatus === "passed" && !result.retry ? result.status : "failed";
    if (status === "passed" && correlation === "unavailable") status = "failed";
    this.cases.push({ name, tier: name, status, durationMs: result.duration, correlation });
    console.log(`Commerce ${name}: correlation ${correlation}`);
    console.log(`Commerce ${name}: ${status}`);
  }
  onEnd(result: FullResult) {
    const stage = process.env.COMMERCE_E2E_RESULT_STAGE;
    if (!stage) throw new Error("Missing private Commerce result stage");
    const passed = this.cases.filter((c) => c.status === "passed").length;
    const skipped = this.cases.filter((c) => c.status === "skipped").length;
    const failed = this.cases.length - passed - skipped + this.errors;
    writeFileSync(
      `${stage}.new`,
      JSON.stringify({
        schemaVersion: 1,
        runId: process.env.COMMERCE_E2E_RUN_ID,
        checkoutSha: process.env.GITHUB_SHA,
        startedAt: this.startedAt,
        finishedAt: new Date().toISOString(),
        total: this.cases.length,
        passed,
        skipped,
        failed: failed || Number(result.status !== "passed"),
        cases: this.cases,
      }),
      { flag: "wx", mode: 0o600 },
    );
    renameSync(`${stage}.new`, stage);
  }
}
