import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { yamlErrors } from "./check-yaml.mjs";
import { pushBase } from "./pre-push.mjs";

test("YAML validation handles every document and never echoes file contents", () => {
  assert.deepEqual(yamlErrors("a: 1\n---\na: 2"), []);
  const errors = yamlErrors("a: 1\n---\nb: 1\nb: private-value");
  assert.equal(errors.length, 1);
  assert.match(errors[0], /4:1/);
  assert.doesNotMatch(errors[0], /private-value/);
  assert.ok(yamlErrors("a: [broken").length);
});

const head = "a".repeat(40);
const previous = "b".repeat(40);
const zero = "0".repeat(40);
const update = (old, next = head) => `HEAD ${next} refs/heads/agent/backend/example ${old}`;

test("pre-push uses Git's actual destination tip even for an explicit child refspec", () => {
  assert.equal(pushBase(update(previous), head, "origin/main"), previous);
  assert.equal(pushBase(update(zero), head, "origin/main"), "origin/main");
  assert.equal(pushBase(update(zero), head, "origin/integration/demo"), "origin/integration/demo");
});

test("first child push selects a unique integration ancestor with or without origin/main", (t) => {
  const cwd = mkdtempSync(join(tmpdir(), "push-base-"));
  t.after(() => rmSync(cwd, { force: true, recursive: true }));
  const git = (...args) => execFileSync("git", args, { cwd, encoding: "utf8" }).trim();
  git("init", "-q");
  git("config", "user.name", "Fixture");
  git("config", "user.email", "fixture@example.invalid");
  const commit = (name) => {
    git("commit", "--allow-empty", "--no-gpg-sign", "-qm", name);
    return git("rev-parse", "HEAD");
  };
  const main = commit("main");
  const base = commit("parent");
  const child = commit("child");
  const first = update(zero, child);
  const resolve = (line = first, override) => pushBase(line, child, override, cwd);
  assert.throws(() => resolve(), /Fetch origin\/main or set NX_BASE/);
  git("update-ref", "refs/remotes/origin/integration/admin", base);
  assert.equal(resolve(), base);
  assert.equal(resolve(first, "explicit"), "explicit");
  assert.equal(resolve(first.replace("agent/", "feature/")), "origin/main");
  assert.equal(resolve(update(previous, child)), previous);
  git("update-ref", "refs/remotes/origin/integration/unrelated", commit("other"));
  assert.equal(resolve(), base);
  git("update-ref", "refs/remotes/origin/integration/landed", main);
  assert.throws(() => resolve(), /Fetch origin\/main or set NX_BASE/);
  git("update-ref", "refs/remotes/origin/main", main);
  assert.equal(resolve(), base);
  assert.equal(pushBase(update(zero, main), main, undefined, cwd), "origin/main");
  git("update-ref", "refs/remotes/origin/integration/ambiguous", child);
  assert.equal(resolve(), "origin/main");
});

test("pre-push ignores tags and deletions and never tests the wrong checkout", () => {
  assert.equal(pushBase("", head), undefined);
  assert.equal(pushBase(update(previous, zero), head), undefined);
  const tag = `refs/tags/v1 ${head} refs/tags/v1 ${zero}`;
  assert.equal(pushBase(tag, head), undefined);
  assert.equal(pushBase(`${tag}\n${update(previous)}\n`, head), previous);
  assert.throws(() => pushBase(update(zero, previous), head), /HEAD/);
});
