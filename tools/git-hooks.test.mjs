import assert from "node:assert/strict";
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

test("pre-push ignores tags and deletions and never tests the wrong checkout", () => {
  assert.equal(pushBase("", head), undefined);
  assert.equal(pushBase(update(previous, zero), head), undefined);
  const tag = `refs/tags/v1 ${head} refs/tags/v1 ${zero}`;
  assert.equal(pushBase(tag, head), undefined);
  assert.equal(pushBase(`${tag}\n${update(previous)}\n`, head), previous);
  assert.throws(() => pushBase(update(zero, previous), head), /HEAD/);
});
