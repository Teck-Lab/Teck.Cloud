import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { parse, stringify } from "yaml";

const source = path.resolve(import.meta.dirname, "../contracts/worker-capacity");
const verifier = path.join(import.meta.dirname, "verify-worker-capacity-contract.mjs");

function contractPath(file) {
  if (file === "README.md") return file;
  if (file === "openapi.yaml" || file.endsWith(".schema.json")) return path.join("http/v1", file);
  assert.match(file, /^example-[a-z-]+\.json$/, `unexpected contract fixture ${file}`);
  return path.join("examples/v1", file);
}

function verify(directory) {
  const result = spawnSync(process.execPath, [verifier], {
    env: { ...process.env, TECK_WORKER_CAPACITY_CONTRACT_ROOT: directory },
    encoding: "utf8",
    timeout: 10000,
  });
  assert.ifError(result.error);
  return result;
}

test("published worker-capacity contract validates offline", () => {
  const result = verify(source);
  assert.equal(result.status, 0, result.stderr);
  assert.match(result.stdout, /Validated 5 hooks, 5 schemas, \d+ fixtures, Ed25519 proof/);
});

function reject(label, file, mutate, reason) {
  test(`rejects ${label}`, (t) => {
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "teck-worker-contract-"));
    t.after(() => fs.rmSync(directory, { recursive: true, force: true }));
    fs.cpSync(source, directory, { recursive: true });
    const target = path.join(directory, contractPath(file));
    const yaml = file.endsWith(".yaml");
    const text = fs.readFileSync(target, "utf8");
    if (file.endsWith(".md")) {
      const changed = mutate(text);
      assert.notEqual(changed, text, `missing mutation target for ${label}`);
      fs.writeFileSync(target, changed);
    } else {
      const data = (yaml ? parse : JSON.parse)(text);
      mutate(data);
      fs.writeFileSync(target, yaml ? stringify(data) : JSON.stringify(data));
    }
    const result = verify(directory);
    assert.equal(result.status, 1, result.stderr);
    assert.match(result.stderr, reason);
  });
}

const manifest = "example-plugin-manifest.json";
const panel = "example-panel-envelope.json";
const agent = "example-agent-envelope.json";
const free = "example-observer-free.json";
const receipt = "example-agent-receipt-envelope.json";
const observerSchema = "observer-projection.schema.json";
const consumeOk = "example-send-consume-ok.json";
const consumeReplay = "example-send-consume-replay-denied.json";
for (const [label, sentence] of [
  ["panel action policy", /Before any lease or provider lookup, the service MUST [^.]+\./],
  [
    "panel denial",
    /A denied action on a visible issue and a visible same-tenant issue outside managed scope [^.]+\./,
  ],
  [
    "fixture allowlist",
    /trusted operator-configured allowlist binding host, installation, workspace, verified tenant, managed issue, allowed panel actions \(request, inspect, release\) and authorized member IDs or roles\./,
  ],
  ["receipt privacy", /Missing lease, missing claim and another run's claim [^.]+\./],
  [
    "receipt ownership lookup",
    /resolve the consumed claim on the scoped lease by validated tenant\/workspace\/issue\/leaseId [^.]+\./,
  ],
  ["issue-local intents", /Never consult another issue's lease or intent\./],
  ["distinct intent scope", /Reusing `intentId` on a different issue [^.]+\./],
  [
    "observer authority",
    "Observer authority comes from an immutable operator-approved fixture target, never from `enrollmentId` or live task enrollment.",
  ],
  [
    "pre-claim admission",
    "Pre-claim admission requires neither a leader turn nor a live enrollment.",
  ],
  [
    "historical readback",
    "Scoped read-only lineage remains available after leader termination or enrollment revocation and cannot grant, renew or extend agent permissions.",
  ],
  [
    "receipt-independent recovery",
    "Bind recovery to the recorded owner, target, submission, marker and native source and trigger, not to receipt availability.",
  ],
  [
    "optional comment selector",
    "`commentId` is an optional selector; native correlation MUST work without a supplied receipt or comment selector.",
  ],
  [
    "transitive retries",
    "The observer MUST traverse every transitively linked `retry_of_task_id` row internally, including deferred rows and unexpected bindings.",
  ],
  [
    "native attempt binding",
    "Every projected attempt binding MUST equal the authorized worker scope.",
  ],
  [
    "scoped non-closure",
    'An out-of-scope descendant or other unprovable closure returns only `{"closed":false}` as lineage, without foreign identifiers, bindings, attempts, counts, states, reasons or topology.',
  ],
  [
    "no pruning",
    "Never export foreign lineage, prune a descendant into absence or certify closure from a visible subset.",
  ],
  [
    "managed adoption",
    "Adopt a managed handoff only with persisted send consumption and unambiguous native provenance.",
  ],
  [
    "helper-only consume",
    "`lease_consume_send` is a private helper-only operation, not an advertised hook or a panel or model-callable permit; keep the five advertised hooks unchanged.",
  ],
  [
    "send deadline",
    "At claim issuance set a nonextendable `sendDeadlineAt` strictly after issuance and no later than either enrollment expiry or claim proof expiry.",
  ],
  [
    "send authority",
    "Reject at the deadline, on revocation or when live claimant authority cannot be confirmed; readiness expiry and receipt are not substitutes.",
  ],
  [
    "send CAS",
    "Atomically consume the unspent authorization on the still-held persisted claim using the original claim input generation and submission, without changing lease generation.",
  ],
  [
    "definite send",
    "Only a definite HTTP 200 success bound to the fresh invocation ID permits that invocation to make one native call, with retries and redirect replay disabled.",
  ],
  [
    "grant replay",
    "Reusing the original grant cannot spend it again, including after restart or through another sender instance.",
  ],
  [
    "send uncertainty",
    "A lost consume reply or crash after consumption and before sending never permits rearming or release based on elapsed time or absence alone.",
  ],
  [
    "sender redaction",
    "The trusted helper exposes only sanitized status to the model, never raw handoff material or native CLI retry guidance.",
  ],
  [
    "send denial",
    'Any mismatched, consumed, expired, revoked or unprovable grant, or an ambiguous consume result, returns only generic non-2xx `{"error":"request_failed"}` and never authorizes a native call.',
  ],
  [
    "claim refusal precedence",
    "Compare supplied generation first (`stale_generation`), then prior consumption (`claim_consumed`), then nonready, cancelled, released-unclaimed, expired or untrustworthy readiness (`not_ready`).",
  ],
  ["MCP error redaction", /The task-isolated helper\/client MUST replace [^.]+\./],
]) {
  reject(
    `removal of ${label}`,
    "README.md",
    (text) => text.replace(sentence, ""),
    new RegExp(`missing ${label}`),
  );
}
reject(
  "receipt absence disclosure",
  "lease-result.schema.json",
  ({ $defs }) => {
    $defs.lease_record_receipt.oneOf[1].properties.code.enum.push("not_found");
  },
  /lease_record_receipt problem not_found/,
);
reject(
  "missing native key ban in nested extensions",
  "lease-result.schema.json",
  ({ $defs }) => {
    delete $defs.extension.properties.nativeIdempotencyKey;
  },
  /extension must forbid nativeIdempotencyKey/,
);
for (const [file, reason] of [
  [agent, /agent envelope/],
  [receipt, /receipt envelope/],
  ["example-receipt-ok.json", /receipt-ok result/],
]) {
  reject(
    `unsafe generation in ${file}`,
    file,
    ({ input, lease }) => {
      (input ?? lease).generation = Number.MAX_SAFE_INTEGER + 1;
    },
    reason,
  );
}
reject(
  "unsafe observer generation schema",
  "observer-projection.schema.json",
  ({ $defs }) => {
    delete $defs.scope.properties.generation.maximum;
  },
  /observer generation/,
);
reject(
  "forged receipt proof signature",
  receipt,
  ({ input: { proof } }) => {
    proof.signature = (proof.signature.startsWith("A") ? "B" : "A") + proof.signature.slice(1);
  },
  /lease_record_receipt Ed25519 proof signature/,
);
reject(
  "receipt using the claim result generation",
  receipt,
  ({ input }) => {
    input.generation += 1;
  },
  /receipt must use the claim input generation/,
);
reject(
  "reused enrollment nonce",
  receipt,
  ({ input: { proof } }) => {
    proof.nonce = JSON.parse(
      fs.readFileSync(path.join(source, contractPath(agent)), "utf8"),
    ).input.proof.nonce;
  },
  /distinct proof nonces/,
);
reject(
  "hook body changed without changing parsed JSON",
  "example-hook-signature.json",
  (vector) => {
    vector.rawBody += " ";
  },
  /raw hook signature/,
);
reject(
  "worker target not bound to enrollment",
  "example-enrollment.json",
  (value) => {
    value.workerAgentId = value.agentId;
  },
  /enrolled worker agent/,
);
for (const field of ["workspaceId", "issueId", "agentId", "runtimeId"]) {
  reject(
    `ordinary retry with a different ${field}`,
    "example-observer-closed-lineage.json",
    ({ response: { lineage } }) => {
      lineage.attempts[1].binding[field] = lineage.leaderRunId;
    },
    /closed-lineage attempt 2 binding/,
  );
}
reject(
  "panel access to claim",
  manifest,
  ({ contributes }) => {
    contributes.hooks.find(({ key }) => key === "lease_claim").triggers.push("ui");
  },
  /lease_claim trigger authority/,
);
reject(
  "subdomain outside exact net consent",
  manifest,
  ({ contributes }) => {
    const hook = contributes.hooks[0];
    hook.transport.url = hook.transport.url.replace("https://", "https://other.");
  },
  /exact HTTPS host/,
);
reject(
  "receipt endpoint accepting a member",
  "openapi.yaml",
  ({ paths }) => {
    paths["/hooks/v1/lease-record-receipt"].post["x-required-actor"].push("member");
  },
  /member/,
);
reject(
  "missing issue selector",
  panel,
  ({ input }) => {
    delete input.issueId;
  },
  /panel envelope/,
);
reject(
  "same-tenant issue substitution",
  panel,
  (delivery) => {
    delivery.issue_id = delivery.actor.id;
  },
  /signed panel issue/,
);
for (const field of ["tenantId", "actor", "target"]) {
  reject(
    `injected ${field}`,
    panel,
    ({ input }) => {
      input[field] = input.issueId;
    },
    /panel envelope/,
  );
}
reject(
  "claim without a grant",
  "example-claim-ok.json",
  (value) => {
    delete value.handoff;
  },
  /grant visibility/,
);
reject(
  "claim schema permitting missing grant",
  "lease-result.schema.json",
  ({ $defs }) => {
    $defs.claimOk.required = $defs.claimOk.required.filter((key) => key !== "handoff");
  },
  /claim success requires handoff/,
);
reject(
  "target in a nested response extension",
  "example-receipt-ok.json",
  (value) => {
    value.extra = [{ target: { issueId: value.lease.issueId } }];
  },
  /receipt-ok result/,
);
reject(
  "protected output on forbidden request",
  "example-unauthorized.json",
  (value) => {
    value.body.lease = { state: "ready" };
  },
  /generic non-2xx/,
);
reject(
  "claim by a comment-triggered leader",
  "example-enrollment.json",
  (value) => {
    value.commentTriggered = true;
  },
  /assignment leader/,
);
reject(
  "forged proof signature",
  agent,
  ({ input: { proof } }) => {
    proof.signature = (proof.signature.startsWith("A") ? "B" : "A") + proof.signature.slice(1);
  },
  /Ed25519 proof signature/,
);
reject(
  "wrong proof argument digest",
  agent,
  ({ input: { proof } }) => {
    proof.argumentsDigest = `sha256:${"0".repeat(64)}`;
  },
  /proof arguments digest/,
);
for (const [field, value] of [
  ["audience", "another-hook"],
  ["operation", "lease_release"],
]) {
  reject(
    `wrong proof ${field}`,
    agent,
    ({ input: { proof } }) => {
      proof[field] = value;
    },
    /agent envelope/,
  );
}
reject(
  "expired invocation proof",
  agent,
  ({ input: { proof } }) => {
    proof.expiresAt = proof.issuedAt;
  },
  /proof lifetime/,
);
reject(
  "stale primary admission",
  free,
  ({ response }) => {
    response.validUntil = response.observedAt;
  },
  /fresh observer snapshot/,
);
for (const field of ["serializationFenceClear", "cleanupClosed"]) {
  reject(
    `eligible with ${field} false`,
    free,
    ({ response }) => {
      response.admission[field] = false;
    },
    /free observer response|native admission gates/,
  );
}
reject(
  "runtime cap reached despite free agent",
  free,
  ({ response: { admission } }) => {
    admission.runtimeAgentLimit = admission.activeRuntimeTaskCount;
  },
  /runtime capacity/,
);
reject(
  "quarantined late retry marked closed",
  "example-observer-quarantined-late-retry.json",
  ({ response }) => {
    response.lineage.closed = true;
  },
  /quarantined-late-retry observer response|unresolved producer/,
);
reject(
  "unrelated trigger comment",
  "example-observer-closed-lineage.json",
  ({ response: { lineage } }) => {
    lineage.triggerCommentId = lineage.workerRunId;
  },
  /exact worker comment trigger/,
);
reject(
  "unknown successful outcome",
  "example-request-ready.json",
  (value) => {
    value.outcome = "approved";
  },
  /request-ready result/,
);
reject(
  "breaking additive lease compatibility",
  "lease-result.schema.json",
  ({ $defs }) => {
    $defs.lease.additionalProperties = false;
  },
  /additive lease response/,
);
reject(
  "observer enrollmentId request shortcut",
  free,
  ({ request }) => {
    request.enrollmentId = "10000000-0000-4000-8000-000000000007";
  },
  /free observer request/,
);
reject(
  "observer enrollmentId response shortcut",
  free,
  ({ response }) => {
    response.enrollmentId = "10000000-0000-4000-8000-000000000007";
  },
  /free observer response/,
);
reject(
  "observer enrollmentId schema shortcut",
  observerSchema,
  ({ $defs }) => {
    $defs.request.properties.enrollmentId = { type: "string", format: "uuid" };
  },
  /observer enrollmentId authority shortcut/,
);
reject(
  "observer admission leader run selector",
  free,
  ({ request, response }) => {
    request.scope.leaderRunId = "10000000-0000-4000-8000-000000000005";
    response.scope.leaderRunId = "10000000-0000-4000-8000-000000000005";
  },
  /free observer (request|response)/,
);
reject(
  "observer lineage missing recorded owner",
  "example-observer-closed-lineage.json",
  ({ request, response }) => {
    delete request.scope.leaderRunId;
    delete response.scope.leaderRunId;
  },
  /closed-lineage observer (request|response)/,
);
reject(
  "observer supplied comment selector mismatch",
  "example-observer-closed-lineage.json",
  ({ request, response }) => {
    request.scope.commentId = "10000000-0000-4000-8000-000000000013";
    response.scope.commentId = "10000000-0000-4000-8000-000000000013";
  },
  /closed-lineage supplied comment selector/,
);
reject(
  "observer correlation requires omitted selector",
  "example-observer-closed-lineage.json",
  ({ request, response }) => {
    request.scope.commentId = "10000000-0000-4000-8000-000000000011";
    response.scope.commentId = "10000000-0000-4000-8000-000000000011";
  },
  /positive native correlation without receipt or comment selector/,
);
for (const [field, value] of [
  ["attempts", []],
  ["taskId", "10000000-0000-4000-8000-000000000099"],
  ["binding", { workspaceId: "10000000-0000-4000-8000-000000000002" }],
  ["state", "completed"],
  ["reason", "timeout"],
  ["quarantined", true],
]) {
  reject(
    `projected foreign ${field} in scoped non-closure`,
    "example-observer-quarantined-late-retry.json",
    ({ response }) => {
      response.lineage[field] = value;
    },
    /quarantined-late-retry observer response|scoped non-closure/,
  );
}
reject(
  "hidden-descendant pruning marked closed",
  "example-observer-quarantined-late-retry.json",
  (data) => {
    data.response.lineage = JSON.parse(
      fs.readFileSync(
        path.join(source, contractPath("example-observer-closed-lineage.json")),
        "utf8",
      ),
    ).response.lineage;
  },
  /quarantined-late-retry must return generic scoped non-closure/,
);
reject(
  "visible subset closed lineage",
  "example-observer-closed-lineage.json",
  ({ response: { lineage } }) => {
    lineage.attempts = [lineage.attempts[0]];
  },
  /closed-lineage complete attempt lineage/,
);
reject(
  "observer source task mismatch",
  "example-observer-closed-lineage.json",
  ({ response: { lineage } }) => {
    lineage.sourceTaskId = lineage.workerRunId;
  },
  /native comment source task/,
);
reject(
  "consume wrong turn",
  consumeOk,
  ({ request }) => {
    request.proof.runId = "10000000-0000-4000-8000-000000000099";
  },
  /consume leader run|enrolled runId/,
);
reject(
  "consume wrong grant lease",
  consumeOk,
  ({ request }) => {
    request.leaseId = "10000000-0000-4000-8000-000000000099";
  },
  /consume lease/,
);
reject(
  "consume wrong grant generation",
  consumeOk,
  ({ request }) => {
    request.generation += 1;
  },
  /consume claim input generation|consume not result generation/,
);
reject(
  "consume wrong grant submission",
  consumeOk,
  ({ request }) => {
    request.submissionId = "10000000-0000-4000-8000-000000000099";
  },
  /consume submission/,
);
reject(
  "consume wrong operation",
  consumeOk,
  ({ request }) => {
    request.proof.operation = "lease_claim";
  },
  /helper input/,
);
reject(
  "consume missing proof",
  consumeOk,
  ({ request }) => {
    delete request.proof;
  },
  /helper input/,
);
reject(
  "consume response invocation mismatch",
  consumeOk,
  ({ response }) => {
    response.invocationId = "10000000-0000-4000-8000-000000000020";
  },
  /consume invocation echo/,
);
reject(
  "consume result exposes grant",
  consumeOk,
  ({ response }) => {
    response.handoff = { submissionId: response.submissionId };
  },
  /send-consume-ok result/,
);
reject(
  "consume result exposes nested lease",
  consumeOk,
  ({ response }) => {
    response.future = [{ lease: { state: "ready" } }];
  },
  /send-consume-ok result/,
);
for (const [label, deadline, reason] of [
  ["at issuance", "2026-12-01T12:00:10Z", /claim send deadline after issuance/],
  ["before consume", "2026-12-01T12:00:11Z", /consume success before send deadline/],
  [
    "after claim proof expiry",
    "2026-12-01T12:01:09Z",
    /claim send deadline bounded by claim proof expiry/,
  ],
  [
    "after enrollment expiry",
    "2026-12-01T12:10:01Z",
    /claim send deadline bounded by enrollment expiry/,
  ],
]) {
  reject(
    `send deadline ${label}`,
    "example-claim-ok.json",
    (value) => {
      value.handoff.sendDeadlineAt = deadline;
    },
    reason,
  );
}
reject(
  "revoked send enrollment",
  "example-enrollment.json",
  (value) => {
    value.revokedAt = "2026-12-01T12:00:00Z";
  },
  /active assignment leader/,
);
reject(
  "original grant replay succeeds",
  consumeReplay,
  (data) => {
    data.response = {
      version: 1,
      outcome: "ok",
      invocationId: data.request.invocationId,
      leaseId: data.request.leaseId,
      generation: data.request.generation,
      submissionId: data.request.submissionId,
    };
  },
  /replay response wrapper|original grant replay/,
);
reject(
  "replay exposes protected failure",
  consumeReplay,
  ({ response }) => {
    response.body = { lease: { state: "ready" } };
  },
  /replay generic failure/,
);
reject(
  "reused consume proof nonce",
  consumeReplay,
  (data) => {
    data.request.proof.nonce = JSON.parse(
      fs.readFileSync(path.join(source, contractPath(consumeOk)), "utf8"),
    ).request.proof.nonce;
  },
  /distinct proof nonces/,
);
reject(
  "helper operation advertised as hook",
  manifest,
  ({ contributes }) => {
    contributes.hooks.push({ ...contributes.hooks[0], key: "lease_consume_send" });
  },
  /five advertised hooks only/,
);
reject(
  "helper route under hook path",
  "openapi.yaml",
  ({ paths }) => {
    paths["/hooks/v1/lease-consume-send"] = paths["/helper/v1/lease-consume-send"];
  },
  /helper route not a hook/,
);
reject(
  "helper route not helper-only",
  "openapi.yaml",
  ({ paths }) => {
    paths["/helper/v1/lease-consume-send"].post["x-helper-only"] = false;
  },
  /helper route must be helper-only/,
);
reject(
  "helper route accepts hook headers",
  "openapi.yaml",
  ({ paths }) => {
    paths["/helper/v1/lease-consume-send"].post.parameters = [];
  },
  /helper route has no host hook headers/,
);
reject(
  "helper route weakens authority",
  "openapi.yaml",
  ({ paths }) => {
    paths["/helper/v1/lease-consume-send"].post["x-required-authority"] =
      "authorized-managed-issue-member-action-or-enrolled-run";
  },
  /helper authority/,
);
reject(
  "consume unknown outcome",
  consumeOk,
  ({ response }) => {
    response.outcome = "future";
  },
  /send-consume-ok result/,
);
