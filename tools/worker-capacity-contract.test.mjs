import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { parse, stringify } from "yaml";

const source = path.resolve(import.meta.dirname, "../docs/contracts/worker-capacity/v1");
const verifier = path.join(import.meta.dirname, "verify-worker-capacity-contract.mjs");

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
    for (const entry of fs.readdirSync(source, { withFileTypes: true })) {
      if (entry.isFile())
        fs.copyFileSync(path.join(source, entry.name), path.join(directory, entry.name));
    }
    const target = path.join(directory, file);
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
for (const [label, sentence] of [
  ["panel action policy", /Before any lease or provider lookup, the service MUST [^.]+\./],
  ["receipt privacy", /Missing lease, missing claim and another run's claim [^.]+\./],
  [
    "receipt ownership lookup",
    /resolve the consumed claim on the scoped lease by validated tenant\/workspace\/issue\/leaseId [^.]+\./,
  ],
  ["issue-local intents", /Never consult another issue's lease or intent\./],
  ["distinct intent scope", /Reusing `intentId` on a different issue [^.]+\./],
  ["transitive retries", /The observer MUST include every transitively linked [^.]+\./],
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
    proof.nonce = JSON.parse(fs.readFileSync(path.join(source, agent), "utf8")).input.proof.nonce;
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
for (const field of ["runtimeId", "agentId"]) {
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
