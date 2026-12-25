import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { parse } from "yaml";

const workflow = parse(
  readFileSync(new URL("../.github/workflows/pr-agent.yml", import.meta.url), "utf8"),
);
const job = workflow.jobs.review;

test("PR Agent runs only on eligible PRs and explicit trusted comments without executing PR code", () => {
  assert.deepEqual(workflow.on, {
    pull_request: { types: ["opened", "reopened", "ready_for_review"] },
    issue_comment: { types: ["created"] },
  });
  assert.match(job.if, /github\.event\.pull_request\.head\.repo\.full_name == github\.repository/);
  assert.match(job.if, /!github\.event\.pull_request\.draft/);
  assert.match(job.if, /teck-agent\[bot\]/);
  assert.match(job.if, /github\.event\.issue\.pull_request/);
  assert.match(job.if, /github\.event\.comment\.author_association/);
  assert.match(job.if, /github\.event\.comment\.body/);
  assert.deepEqual(job.permissions, { contents: "read", "pull-requests": "write" });
  assert.equal(job.steps.length, 1);
  assert.match(job.steps[0].uses, /^docker:\/\/pragent\/pr-agent@sha256:[a-f0-9]{64}$/);
});

test("PR Agent uses the coding route and leaves approval, title and description with their owners", () => {
  const { env } = job.steps[0];
  assert.match(env.OPENAI_KEY, /^\$\{\{ secrets\.LITELLM_API_KEY \}\}$/);
  assert.equal(env["OPENAI.API_BASE"], "https://litellm.tecklab.dk/v1");
  assert.equal(env["CONFIG.MODEL"], "openai/deepseek-v4.1-flash");
  assert.deepEqual(JSON.parse(env["CONFIG.FALLBACK_MODELS"]), []);
  assert.deepEqual(JSON.parse(env["CONFIG.ADDITIONAL_REASONING_EFFORT_MODELS"]), [
    env["CONFIG.MODEL"],
  ]);
  assert.equal(env["CONFIG.REASONING_EFFORT"], "max");
  assert.equal(env["LITELLM.CUSTOM_LLM_PROVIDER"], "openai");
  assert.equal(env["LITELLM.FORCE_STREAMING_CUSTOM_LLM_PROVIDER"], "openai");
  assert.deepEqual(JSON.parse(env["LITELLM.FORCE_STREAMING_API_BASE_SUBSTRINGS"]), [
    env["OPENAI.API_BASE"],
  ]);
  assert.equal(env["LITELLM.ADD_SESSION_ID_TO_REQUESTS"], "true");
  assert.equal(env["CONFIG.ENABLE_AUTO_APPROVAL"], "false");
  assert.equal(env["PR_DESCRIPTION.PUBLISH_DESCRIPTION_AS_COMMENT"], "true");
});
