import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { runInNewContext } from "node:vm";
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
  assert.ok(
    job.if.includes(
      'fromJSON(\'["OWNER","MEMBER","COLLABORATOR"]\'), github.event.comment.author_association',
    ),
  );
  assert.ok(
    job.if.includes('fromJSON(\'["/review","/describe","/improve"]\'), github.event.comment.body'),
  );
  assert.ok(job.if.includes("startsWith(github.event.comment.body, '/ask ')"));
  assert.deepEqual(job.permissions, { contents: "read", "pull-requests": "write" });
  assert.equal(job.steps.length, 2);
  assert.match(job.steps[0].uses, /^docker:\/\/pragent\/pr-agent@sha256:[a-f0-9]{64}$/);
  assert.match(job.steps[1].uses, /^actions\/github-script@[a-f0-9]{40}$/);
});

test("PR Agent uses the coding route and leaves approval, title and description with their owners", () => {
  const { env } = job.steps[0];
  assert.match(env.OPENAI_KEY, /^\$\{\{ secrets\.LITELLM_API_KEY \}\}$/);
  assert.equal(env["OPENAI.API_BASE"], "https://litellm.tecklab.dk/v1");
  assert.equal(env["CONFIG.MODEL"], "openai/deepseek-v4.1-flash");
  assert.deepEqual(JSON.parse(env["CONFIG.FALLBACK_MODELS"]), ["openai/gpt-6-luna"]);
  assert.equal(env["CONFIG.RETRY_SAME_MODEL_ON_LENGTH"], "false");
  assert.equal(job["timeout-minutes"], 20);
  assert.deepEqual(JSON.parse(env["CONFIG.ADDITIONAL_REASONING_EFFORT_MODELS"]), [
    env["CONFIG.MODEL"],
  ]);
  assert.equal(env["CONFIG.REASONING_EFFORT"], "high");
  assert.equal(env["LITELLM.CUSTOM_LLM_PROVIDER"], "openai");
  assert.equal(env["LITELLM.FORCE_STREAMING_CUSTOM_LLM_PROVIDER"], "openai");
  assert.deepEqual(JSON.parse(env["LITELLM.FORCE_STREAMING_API_BASE_SUBSTRINGS"]), [
    env["OPENAI.API_BASE"],
  ]);
  assert.equal(env["LITELLM.ADD_SESSION_ID_TO_REQUESTS"], "true");
  assert.equal(env["CONFIG.ENABLE_AUTO_APPROVAL"], "false");
  assert.equal(env["CONFIG.USE_REPO_SETTINGS_FILE"], "false");
  assert.equal(env["GITHUB_ACTION_CONFIG.AUTO_REVIEW"], "true");
  assert.equal(env["GITHUB_ACTION_CONFIG.AUTO_DESCRIBE"], "true");
  assert.equal(env["PR_DESCRIPTION.PUBLISH_DESCRIPTION_AS_COMMENT"], "true");
  assert.equal(env["PR_DESCRIPTION.PUBLISH_DESCRIPTION_AS_COMMENT_PERSISTENT"], "true");
  assert.equal(env["PR_DESCRIPTION.ENABLE_PR_TYPE"], "false");
  assert.equal(env["PR_DESCRIPTION.ENABLE_PR_DIAGRAM"], "true");
});

test("summary cleanup preserves the diagram, file walkthrough and PR Agent identity on refresh", async () => {
  const marker = "<!-- pr-agent:describe:persistent -->";
  const content =
    "New behavior\n\n### Diagram Walkthrough\n\n```mermaid\nflowchart LR\nA-->B\n```\n<details>Files</details>";
  const bot = { login: "github-actions[bot]" };
  const updates = [];
  const context = { repo: { owner: "example", repo: "app" }, issue: { number: 42 } };
  const issues = { listComments() {}, updateComment: (change) => updates.push(change) };
  const summary = { id: 1, user: bot };
  const comments = [summary, { id: 2, user: bot, body: "## PR Reviewer Guide" }];
  const github = { rest: { issues }, paginate: async () => comments };
  const run = () =>
    runInNewContext(`(async () => { ${job.steps[1].with.script} })()`, { context, github });
  for (const header of ["", "#### (Describe updated until commit abc)\n\n"]) {
    summary.body = `## Title\n\n${marker}\n\n${header}Original title\n\n___\n### **Description**\n${content}`;
    comments.push({ id: 3, user: { login: "contributor" }, body: summary.body });
    await run();
    assert.equal(updates.length, 1);
    const change = updates.pop();
    assert.equal(change.comment_id, summary.id);
    assert.equal(change.body, `${marker}\n\n### Summary\n\n${content}`);
    summary.body = change.body;
    await run();
    assert.equal(updates.length, 0);
  }
  summary.body = `## Title\n\n${marker}\n\nUnrecognized format`;
  await run();
  assert.equal(updates.length, 0);
});
