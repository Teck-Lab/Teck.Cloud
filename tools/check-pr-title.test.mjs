import assert from "node:assert/strict";
import test from "node:test";
import { validateCommitMessage, validateTitle } from "./check-pr-title.mjs";

test("local commit checks lint the subject and preserve managed trailers", async () => {
  const trailer = "\r\n\r\nCo-authored-by: Example <example@example.invalid>\r\n";
  assert.equal((await validateCommitMessage(`fix(orders): handle retries${trailer}`)).valid, true);
  assert.equal((await validateCommitMessage(`Update stuff${trailer}`)).valid, false);
  assert.equal((await validateCommitMessage("")).valid, false);
});

test("merge and autosquash subjects are local exceptions only", async () => {
  for (const subject of ["Merge branch 'main' into agent/example", "fixup! feat: add checkout"]) {
    assert.equal((await validateCommitMessage(subject)).valid, true);
    assert.equal((await validateTitle(subject)).valid, false);
  }
});

test("accepts scoped, breaking and dependency update titles", async () => {
  for (const title of [
    "feat(billing): add invoice export",
    "fix!: reject invalid tenants",
    "chore(deps): bump the nuget group with 12 updates",
  ]) {
    assert.equal((await validateTitle(title)).valid, true, title);
  }
});

test("rejects empty, multiline, missing subject and nonconventional titles", async () => {
  for (const title of [
    "",
    "fix: ",
    "Update stuff",
    "fix: valid\n\nfeat: another header",
    "random: update",
  ]) {
    assert.equal((await validateTitle(title)).valid, false, title);
  }
});
