import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import type {
  FullResult,
  Reporter,
  TestCase,
  TestResult,
  TestStep,
} from "@playwright/test/reporter";

export default class CommerceReporter implements Reporter {
  private readonly cases: { name: string; tier: string; status: string; durationMs: number }[] = [];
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
    const status = test.expectedStatus === "passed" && !result.retry ? result.status : "failed";
    this.cases.push({ name, tier: name, status, durationMs: result.duration });
    console.log(`Commerce ${name}: ${status}`);
  }
  async onEnd(result: FullResult) {
    const directory = join(import.meta.dirname, "TestResults");
    mkdirSync(directory, { recursive: true });
    const passed = this.cases.filter((c) => c.status === "passed").length;
    const skipped = this.cases.filter((c) => c.status === "skipped").length;
    const failed = this.cases.length - passed - skipped + this.errors;
    writeFileSync(
      join(directory, "commerce-e2e-result.json"),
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
    );
  }
}
