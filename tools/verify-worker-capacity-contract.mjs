import assert from "node:assert/strict";
import { createHash, createHmac, createPublicKey, timingSafeEqual, verify } from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { parse } from "yaml";

const root =
  process.env.TECK_WORKER_CAPACITY_CONTRACT_ROOT ??
  path.resolve(import.meta.dirname, "../docs/contracts/worker-capacity/v1");
const read = (file) => fs.readFileSync(path.join(root, file), "utf8");
const api = parse(read("openapi.yaml"));
const documents = new Map();
const examples = new Map();
for (const file of fs.readdirSync(root)) {
  if (file.endsWith(".schema.json")) {
    const schema = JSON.parse(read(file));
    assert.equal(schema.$schema, "https://json-schema.org/draft/2020-12/schema");
    assert.equal(schema.$id, `https://api.teck.cloud/contracts/worker-capacity/v1/${file}`);
    documents.set(file, schema);
  } else if (file.startsWith("example-") && file.endsWith(".json")) {
    examples.set(file.slice(8, -5), JSON.parse(read(file)));
  }
}
const used = new Set();
function example(name) {
  assert.ok(examples.has(name), `missing example-${name}.json`);
  used.add(name);
  return examples.get(name);
}

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const utc = /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z$/;
function isType(value, type) {
  if (type === "integer") return Number.isInteger(value);
  if (type === "null") return value === null;
  if (type === "array") return Array.isArray(value);
  if (type === "object")
    return value !== null && typeof value === "object" && !Array.isArray(value);
  return typeof value === type;
}

// The draft 2020-12 subset used here, including $ref siblings and recursive extension data.
// Resolve only registered local documents. Never retrieve a URI supplied by a fixture.
function matches(schema, value, document = api, depth = 0) {
  assert.ok(depth < 128, "cyclic reference or excessive nesting");
  if (typeof schema === "boolean") return schema;
  const test = (child) => matches(child, value, document, depth + 1);
  if (schema.$ref) {
    const [file, fragment] = schema.$ref.split("#");
    const target = file ? documents.get(file) : document;
    const resolved = fragment
      ? fragment
          .slice(1)
          .split("/")
          .reduce((s, key) => s?.[key], target)
      : target;
    assert.notEqual(resolved, undefined, `unresolved reference ${schema.$ref}`);
    if (!matches(resolved, value, target, depth + 1)) return false;
  }
  if (schema.type && ![schema.type].flat().some((type) => isType(value, type))) return false;
  if (Object.hasOwn(schema, "const") && schema.const !== value) return false;
  if (schema.enum && !schema.enum.includes(value)) return false;
  if (schema.allOf && !schema.allOf.every(test)) return false;
  if (schema.anyOf && !schema.anyOf.some(test)) return false;
  if (schema.oneOf && schema.oneOf.filter(test).length !== 1) return false;
  if (schema.if && !test((test(schema.if) ? schema.then : schema.else) ?? true)) return false;
  if (isType(value, "object")) {
    if (schema.required?.some((key) => !Object.hasOwn(value, key))) return false;
    const properties = schema.properties ?? {};
    for (const [key, item] of Object.entries(value)) {
      const child = Object.hasOwn(properties, key) ? properties[key] : schema.additionalProperties;
      if (child !== undefined && !matches(child, item, document, depth + 1)) return false;
    }
  } else if (Array.isArray(value)) {
    if (
      value.length < schema.minItems ||
      (schema.uniqueItems && new Set(value).size !== value.length)
    )
      return false;
    if (
      schema.items !== undefined &&
      !value.every((item) => matches(schema.items, item, document, depth + 1))
    )
      return false;
  } else if (typeof value === "string") {
    if (
      value.length < schema.minLength ||
      (schema.pattern && !new RegExp(schema.pattern).test(value))
    )
      return false;
    if (schema.format === "uuid" && !uuid.test(value)) return false;
    if (
      schema.format === "date-time" &&
      (!utc.test(value) ||
        !Number.isFinite(Date.parse(value)) ||
        new Date(value).toISOString().slice(0, 19) !== value.slice(0, 19))
    )
      return false;
  } else if (typeof value === "number" && (value < schema.minimum || value > schema.maximum))
    return false;
  return true;
}

const reference = (name, key) => ({ $ref: `${name}.schema.json${key ? `#/$defs/${key}` : ""}` });
const input = (key) => reference("lease-operation", key);
const envelope = (key) => reference("hook-envelope", key);
const result = (key) => reference("lease-result", key);
const sha256 = (text) => createHash("sha256").update(text).digest("hex");
const host = "worker-capacity.fixture.internal";
const manifest = example("plugin-manifest");
const panel = example("panel-envelope");
const agent = example("agent-envelope");
const receipt = example("agent-receipt-envelope");
const enrollment = example("enrollment");
const pending = example("request-pending");
const claim = example("claim-ok");
const unauthorized = example("unauthorized");
const codes = {
  lease_request: ["intent_conflict"],
  lease_inspect: ["not_found"],
  lease_release: ["not_found"],
  lease_claim: ["not_found", "not_ready", "stale_generation", "claim_consumed"],
  lease_record_receipt: ["receipt_conflict"],
};
const operations = Object.keys(codes);
const route = (key) => `/hooks/v1/${key.replaceAll("_", "-")}`;
const selectors = ["issueId", "leaseId"];
const generationRule = { type: "integer", minimum: 1, maximum: Number.MAX_SAFE_INTEGER };
const uuidRule = { type: "string", format: "uuid" };
const bindingFields = ["workspaceId", "issueId", "agentId", "runtimeId"];
const argsByKey = {
  lease_request: ["issueId", "intentId", "workerClass"],
  lease_inspect: selectors,
  lease_release: selectors,
  lease_claim: [...selectors, "generation"],
  lease_record_receipt: [...selectors, "generation", "submissionId", "commentId"],
};

function checkRules() {
  const readme = read("README.md").replace(/\s+/g, " ");
  const rules = {
    "panel action policy":
      "Before any lease or provider lookup, the service MUST authorize the signed member for the requested action on the managed issue through its own per-issue policy.",
    "fixture allowlist":
      "trusted operator-configured allowlist binding host, installation, workspace, verified tenant, managed issue, allowed panel actions (request, inspect, release) and authorized member IDs or roles.",
    "panel denial":
      "A denied action on a visible issue and a visible same-tenant issue outside managed scope receive the same generic 403 before lookup",
    "receipt privacy":
      "Missing lease, missing claim and another run's claim yield the same generic 403 with no business result or protected output.",
    "receipt ownership lookup":
      "resolve the consumed claim on the scoped lease by validated tenant/workspace/issue/leaseId and authenticated original claimant leader run; do not include `submissionId` in the authorization lookup.",
    "issue-local intents": "Never consult another issue's lease or intent.",
    "distinct intent scope": "Reusing `intentId` on a different issue is distinct, not a conflict.",
    "transitive retries":
      "The observer MUST include every transitively linked `retry_of_task_id` row, including deferred rows and unexpected bindings.",
    "native attempt binding":
      "Each attempt projects its native `binding` (workspace, issue, agent and runtime).",
    "MCP error redaction":
      "The task-isolated helper/client MUST replace all raw MCP transport, protocol and tool errors with one generic safe failure before exposing anything to the model.",
  };
  for (const [label, rule] of Object.entries(rules))
    assert.ok(readme.includes(rule), `missing ${label} in README`);
}

function keysAre(object, names, label) {
  assert.deepEqual(Object.keys(object).sort(), [...names].sort(), label);
}
function display(name) {
  assert.ok(
    name.trim() && name === name.trim() && !/[\r\n]/.test(name) && Buffer.byteLength(name) <= 160,
    "invalid display name",
  );
}
function checkManifest() {
  keysAre(manifest, [
    "manifest_version",
    "key",
    "name",
    "description",
    "version",
    "author",
    "scopes",
    "contributes",
  ]);
  assert.equal(manifest.manifest_version, 1);
  assert.equal(manifest.key, "cloud.teck.worker-capacity");
  assert.equal(manifest.version, "1.0.0");
  display(manifest.name);
  keysAre(manifest.author, ["name"]);
  display(manifest.author.name);
  assert.ok(
    Buffer.byteLength(manifest.description) <= 2000 && !manifest.description.includes("\r"),
  );
  assert.deepEqual(manifest.scopes, [`net:${host}`], "only the exact fixture host may be granted");
  keysAre(manifest.contributes, ["surfaces", "hooks"]);
  const { surfaces, hooks } = manifest.contributes;
  assert.deepEqual(surfaces, [
    { key: "worker_capacity", type: "issue_panel", name: "Worker capacity", entry: "ui/main.js" },
  ]);
  assert.deepEqual(hooks.map((hook) => hook.key).sort(), [...operations].sort());
  const clean = (name) => name.replace(/[^a-zA-Z0-9_]+/g, "_").replace(/^_+|_+$/g, "");
  const prefix = `${clean(manifest.key.split(".").at(-1))}_${sha256(manifest.key).slice(0, 6)}`;
  for (const hook of hooks) {
    const { key, input_schema: schema } = hook;
    keysAre(hook, [
      "key",
      "name",
      "description",
      "triggers",
      "input_schema",
      "transport",
      "timeout_ms",
    ]);
    display(hook.name);
    assert.ok(hook.description.trim() && Buffer.byteLength(hook.description) <= 2000);
    assert.equal(
      `${prefix}__${clean(key.replaceAll("-", "__"))}`,
      `worker_capacity_e2fe86__${key}`,
    );
    assert.deepEqual(
      hook.transport,
      { type: "http", url: `https://${host}${route(key)}` },
      `${key} exact HTTPS host and route`,
    );
    assert.ok(
      Number.isInteger(hook.timeout_ms) && hook.timeout_ms >= 100 && hook.timeout_ms <= 30000,
    );
    assert.deepEqual(
      schema,
      documents.get("lease-operation.schema.json").$defs[key],
      `${key} tool arguments`,
    );
    assert.equal(schema.type, "object");
    assert.equal(schema.additionalProperties, false);
    keysAre(schema.properties, argsByKey[key], `${key} selectors only`);
    assert.deepEqual([...schema.required].sort(), [...argsByKey[key]].sort());
    for (const [field, rule] of Object.entries(schema.properties)) {
      if (field === "workerClass") assert.deepEqual(rule, { const: "local-omp" });
      else if (field === "generation") assert.deepEqual(rule, generationRule);
      else assert.deepEqual(rule, uuidRule);
    }
    const delivered = documents.get("lease-operation.schema.json").$defs[`${key}_agent`];
    assert.deepEqual(
      delivered,
      {
        ...schema,
        required: [...schema.required, "proof"],
        properties: {
          ...schema.properties,
          proof: { ...reference("launch-proof"), properties: { operation: { const: key } } },
        },
      },
      `${key} closed proof-bearing input`,
    );
  }
}

function checkApi() {
  assert.equal(api.openapi, "3.1.0");
  assert.equal(api.info.version, "1.0.0");
  assert.deepEqual(api.servers, [{ url: `https://${host}` }]);
  keysAre(api.paths, operations.map(route));
  const headers = {
    Timestamp: ["X-Multica-Timestamp", { type: "string", pattern: "^[0-9]+$" }],
    Signature: ["X-Multica-Signature", { type: "string", pattern: "^v1=[0-9a-f]{64}$" }],
    Installation: ["X-Multica-Plugin-Installation", { type: "string", format: "uuid" }],
    UserAgent: ["User-Agent", { const: "Multica-Hooks/1" }],
  };
  for (const [name, [wire, schema]] of Object.entries(headers)) {
    const header = api.components.parameters[name];
    assert.equal(header.in, "header");
    assert.equal(header.name, wire);
    assert.equal(header.required, true);
    assert.deepEqual(header.schema, schema);
  }
  const media = (schema) => ({ "application/json": { schema } });
  const failures = ["400", "401", "403", "413", "415", "503"];
  const failure = result("failure");
  keysAre(unauthorized, ["status", "body"]);
  assert.ok(
    unauthorized.status === 403 && matches(failure, unauthorized.body),
    "generic non-2xx only",
  );
  assert.deepEqual(
    documents.get("lease-result.schema.json").$defs.failure,
    {
      type: "object",
      required: ["error"],
      properties: { error: { const: "request_failed" } },
      additionalProperties: false,
    },
    "non-2xx must not expose protected data",
  );
  for (const status of failures) {
    const response = api.components.responses[`Failure${status}`];
    keysAre(response, ["description", "content"]);
    assert.deepEqual(response.content, media(failure));
  }
  const leaderAuthority = {
    lease_claim: "enrolled-assignment-leader",
    lease_record_receipt: "original-enrolled-assignment-leader-claim-owner",
  };
  for (const { key, triggers } of manifest.contributes.hooks) {
    const leaderOnly = Object.hasOwn(leaderAuthority, key);
    const item = api.paths[route(key)];
    keysAre(item, ["post"]);
    const op = item.post;
    assert.equal(op.operationId, key);
    assert.deepEqual(
      triggers,
      leaderOnly ? ["agent"] : ["ui", "agent"],
      `${key} trigger authority`,
    );
    assert.deepEqual(op["x-required-trigger"], triggers);
    assert.deepEqual(op["x-required-actor"], leaderOnly ? ["agent"] : ["member", "agent"]);
    assert.equal(
      op["x-required-authority"],
      leaderAuthority[key] ?? "authorized-managed-issue-member-action-or-enrolled-run",
      `${key} required authority`,
    );
    assert.deepEqual(
      op.parameters,
      Object.keys(headers).map((name) => ({ $ref: `#/components/parameters/${name}` })),
    );
    assert.deepEqual(op.requestBody, { required: true, content: media(envelope(key)) });
    keysAre(op.responses, ["200", ...failures]);
    assert.deepEqual(op.responses[200].content, media(result(key)));
    for (const status of failures)
      assert.deepEqual(op.responses[status], { $ref: `#/components/responses/Failure${status}` });
    for (const code of new Set([...Object.values(codes).flat(), "unknown"])) {
      assert.equal(
        matches(result(key), { version: 1, outcome: "problem", code, future: true }),
        codes[key].includes(code),
        `${key} problem ${code}`,
      );
    }
    assert.equal(matches(result(key), claim), key === "lease_claim", `${key} grant visibility`);
    assert.equal(matches(result(key), pending), key !== "lease_claim", `${key} grant requirement`);
  }
}

function checkHookSignature() {
  const vector = example("hook-signature");
  keysAre(vector, [
    "deploymentKeyHex",
    "installationId",
    "timestamp",
    "rawBody",
    "signature",
    "toleranceSeconds",
  ]);
  const { deploymentKeyHex, installationId, timestamp, rawBody, signature, toleranceSeconds } =
    vector;
  assert.match(deploymentKeyHex, /^[0-9a-f]{64}$/);
  assert.equal(installationId, enrollment.installationId);
  assert.match(timestamp, /^[0-9]+$/);
  assert.match(signature, /^v1=[0-9a-f]{64}$/);
  assert.equal(toleranceSeconds, 300);
  assert.ok(
    Math.abs(Number(timestamp) - Date.parse(panel.occurred_at) / 1000) <= toleranceSeconds,
    "hook timestamp within fixed fixture clock tolerance",
  );
  const installationKey = createHmac("sha256", Buffer.from(deploymentKeyHex, "hex"))
    .update(`multica-plugin-hook-signature:v1:${installationId}`)
    .digest();
  const expected = createHmac("sha256", installationKey)
    .update(timestamp)
    .update(".")
    .update(rawBody)
    .digest();
  assert.ok(
    timingSafeEqual(expected, Buffer.from(signature.slice(3), "hex")),
    "raw hook signature",
  );
  assert.deepEqual(JSON.parse(rawBody), panel, "signed body matches validated panel envelope");
}

function checkProof(delivery, key) {
  const { proof, ...args } = delivery.input;
  assert.equal(delivery.actor.id, enrollment.agentId);
  assert.equal(delivery.actor.type, "agent");
  assert.equal(delivery.trigger, "agent");
  assert.equal(proof.operation, delivery.hook_key);
  assert.equal(proof.audience, "worker-capacity-hook-v1");
  assert.ok(enrollment.allowedOperations.includes(proof.operation));
  const tuple = [
    "enrollmentId",
    "installationId",
    "workspaceId",
    "issueId",
    "agentId",
    "runId",
    "keyId",
  ];
  for (const field of tuple) assert.equal(proof[field], enrollment[field], `enrolled ${field}`);
  const issued = Date.parse(proof.issuedAt);
  const expires = Date.parse(proof.expiresAt);
  const delivered = Date.parse(delivery.occurred_at);
  assert.ok(
    Date.parse(enrollment.issuedAt) <= issued &&
      issued <= delivered &&
      delivered < expires &&
      expires - issued <= 120000 &&
      expires <= Date.parse(enrollment.expiresAt),
    "proof lifetime and enrollment window",
  );
  // All v1 arguments are flat UUID/class strings or a positive generation; JCS sorts their keys.
  assert.ok(Number.isSafeInteger(args.generation));
  const canonical = JSON.stringify(args, Object.keys(args).sort());
  assert.equal(proof.argumentsDigest, `sha256:${sha256(canonical)}`, "proof arguments digest");
  const transcript = [
    "worker-capacity-proof-v1",
    proof.audience,
    proof.operation,
    ...tuple.map((field) => proof[field]),
    proof.nonce,
    proof.issuedAt,
    proof.expiresAt,
    proof.argumentsDigest,
  ].join("\n");
  const signature = Buffer.from(proof.signature, "base64url");
  assert.equal(signature.toString("base64url"), proof.signature, "canonical proof signature");
  assert.ok(
    verify(null, Buffer.from(transcript), key, signature),
    `${proof.operation} Ed25519 proof signature`,
  );
}

function checkAuthority() {
  assert.ok(matches(envelope("lease_request"), panel), "panel envelope and selectors");
  assert.ok(matches(envelope("lease_claim"), agent), "agent envelope and launch proof");
  assert.ok(
    matches(envelope("lease_record_receipt"), receipt),
    "receipt envelope and launch proof",
  );
  assert.ok(matches(reference("launch-proof", "enrollment"), enrollment), "broker enrollment");
  const broker = documents.get("launch-proof.schema.json").$defs.enrollment;
  assert.ok(broker.required.includes("workerAgentId"));
  assert.deepEqual(broker.properties.workerAgentId, uuidRule);
  assert.equal(panel.trigger, "ui");
  assert.equal(panel.actor.type, "member");
  assert.equal(panel.issue_id, panel.input.issueId, "signed panel issue");
  checkHookSignature();
  const deliveries = [panel, agent, receipt];
  assert.equal(new Set(deliveries.map((d) => d.invocation_id)).size, deliveries.length);
  for (const delivery of deliveries) {
    assert.ok(matches(envelope(), delivery));
    assert.ok(matches(input(), delivery.input));
    assert.ok(
      !("callback_token" in delivery || "callback_url" in delivery),
      "no callback credentials in fixtures",
    );
    assert.equal(delivery.installation_id, enrollment.installationId);
    assert.equal(delivery.workspace_id, enrollment.workspaceId);
    assert.equal(delivery.input.issueId, enrollment.issueId);
  }
  assert.equal(enrollment.hostId, "test-only-host");
  assert.equal(enrollment.approvedSquad, "fixture-squad");
  assert.equal(enrollment.approvedRole, "leader");
  assert.ok(
    enrollment.leader && !enrollment.commentTriggered && enrollment.revokedAt === null,
    "active assignment leader",
  );
  assert.equal(claim.handoff.target.agentId, enrollment.workerAgentId, "enrolled worker agent");
  assert.equal(claim.handoff.target.runtimeId, enrollment.runtimeId, "enrolled worker runtime");
  assert.notEqual(agent.input.proof.nonce, receipt.input.proof.nonce, "distinct proof nonces");
  assert.equal(receipt.input.leaseId, agent.input.leaseId, "receipt lease");
  assert.equal(
    receipt.input.generation,
    agent.input.generation,
    "receipt must use the claim input generation",
  );
  assert.equal(receipt.input.submissionId, claim.handoff.submissionId, "receipt submission");
  assert.equal(
    receipt.input.commentId,
    example("observer-closed-lineage").response.lineage.commentId,
    "receipt comment",
  );
  const publicKey = createPublicKey({
    format: "jwk",
    key: { kty: "OKP", crv: "Ed25519", x: enrollment.publicKey },
  });
  checkProof(agent, publicKey);
  checkProof(receipt, publicKey);

  // Probe all wire branches separately from the cryptographic vectors above.
  const values = { ...receipt.input, ...panel.input };
  for (const key of operations) {
    const args = Object.fromEntries(argsByKey[key].map((name) => [name, values[name]]));
    const member = { ...panel, hook_key: key, input: args };
    const tool = {
      ...agent,
      hook_key: key,
      input: { ...args, proof: { ...agent.input.proof, operation: key } },
    };
    const shared = manifest.contributes.hooks
      .find((hook) => hook.key === key)
      .triggers.includes("ui");
    assert.equal(matches(envelope(key), member), shared, `${key} panel authority`);
    assert.ok(matches(envelope(key), tool), `${key} agent input`);
    assert.ok(!matches(envelope(key), { ...tool, input: args }), `${key} proof required`);
    assert.ok(
      !matches(envelope(key), { ...tool, issue_id: args.issueId }),
      "no signed agent issue",
    );
    assert.ok(!matches(envelope(key), { ...member, input: tool.input }), "no panel proof");
    assert.ok(!matches(envelope(key), { ...member, trigger: "manual" }), "manual disabled");
    if (shared) {
      const { issue_id, ...withoutIssue } = member;
      assert.ok(issue_id && !matches(envelope(key), withoutIssue), "signed issue required");
    }
    for (const field of ["tenantId", "actor", "target", "runId", "workspaceId"]) {
      assert.ok(
        !matches(envelope(key), { ...tool, input: { ...tool.input, [field]: args.issueId } }),
        `${key} client ${field}`,
      );
    }
  }
}

function checkResults() {
  const expected = {
    "request-pending": ["lease_request", "pending", 1],
    "request-ready": ["lease_request", "ready", 2],
    "request-replay": ["lease_request", "ready", 2],
    "claim-ok": ["lease_claim", "handoff_unconfirmed", 3],
    "receipt-ok": ["lease_record_receipt", "handoff_unconfirmed", 3],
    "release-cancelled": ["lease_release", "cancelled", 3],
    "release-still-held": ["lease_release", "handoff_unconfirmed", 3],
  };
  for (const [name, [key, state, generation]] of Object.entries(expected)) {
    const value = example(name);
    assert.ok(matches(result(key), value) && matches(result(), value), `${name} result`);
    const { lease } = value;
    assert.equal(value.outcome, "ok");
    assert.equal(lease.state, state);
    assert.equal(lease.generation, generation);
    assert.equal(lease.leaseId, agent.input.leaseId);
    assert.equal(lease.intentId, panel.input.intentId);
    assert.equal(lease.issueId, panel.input.issueId);
    assert.equal(lease.createdAt, pending.lease.createdAt);
    assert.ok(Date.parse(lease.createdAt) <= Date.parse(lease.updatedAt));
    assert.ok(
      matches(result(key), { ...value, future: true, lease: { ...lease, future: [{ ok: true }] } }),
      "additive lease response",
    );
    if (state === "ready")
      assert.ok(Date.parse(lease.updatedAt) < Date.parse(lease.readyExpiresAt));
    if (state === "handoff_unconfirmed") assert.deepEqual(lease, claim.lease);
  }
  for (const [name, [key, code]] of Object.entries({
    "request-conflict": ["lease_request", "intent_conflict"],
    "inspect-not-found": ["lease_inspect", "not_found"],
    "claim-not-ready": ["lease_claim", "not_ready"],
    "claim-stale-generation": ["lease_claim", "stale_generation"],
    "claim-consumed": ["lease_claim", "claim_consumed"],
    "receipt-conflict": ["lease_record_receipt", "receipt_conflict"],
  })) {
    const problem = example(name);
    assert.ok(
      matches(result(key), problem) && problem.outcome === "problem" && problem.code === code,
      `${name} problem`,
    );
  }
  const ready = example("request-ready");
  assert.deepEqual(
    example("request-replay").lease,
    ready.lease,
    "canonical current lease on replay",
  );
  assert.equal(agent.input.generation, ready.lease.generation);
  assert.ok(Date.parse(agent.occurred_at) < Date.parse(ready.lease.readyExpiresAt));
  const { handoff, ...withoutGrant } = claim;
  assert.ok(!matches(result("lease_claim"), withoutGrant), "claim success requires handoff");
  const { readyExpiresAt, ...withoutExpiry } = ready.lease;
  assert.ok(
    !matches(result("lease_request"), { ...ready, lease: withoutExpiry }),
    "ready requires expiry",
  );
  assert.ok(
    !matches(result("lease_request"), { ...pending, lease: { ...pending.lease, readyExpiresAt } }),
    "only ready carries expiry",
  );
  assert.equal(handoff.intentId, claim.lease.intentId);
  assert.equal(handoff.target.issueId, claim.lease.issueId);
  assert.equal(handoff.target.workspaceId, agent.workspace_id);
  assert.notEqual(handoff.target.agentId, agent.actor.id);
  assert.ok(
    matches(result("lease_claim"), {
      ...claim,
      handoff: { ...handoff, future: 1, target: { ...handoff.target, future: 1 } },
    }),
    "additive grant",
  );
  const defs = documents.get("lease-result.schema.json").$defs;
  assert.deepEqual(defs.lease.properties.generation, generationRule, "lease generation");
  const state = defs.lease.properties.state;
  assert.deepEqual(state["x-known-enum-values"], [
    "pending",
    "ready",
    "handoff_unconfirmed",
    "delegated",
    "released",
    "cancelled",
  ]);
  assert.ok(
    matches(result("lease_inspect"), {
      ...pending,
      lease: { ...pending.lease, state: "new_state" },
    }),
    "unknown display state",
  );
  assert.ok(
    !matches(result("lease_claim"), { ...claim, lease: { ...claim.lease, state: "new_state" } }),
    "unknown state cannot grant",
  );
  assert.ok(
    !matches(result("lease_request"), { ...pending, outcome: "future" }),
    "unknown outcome",
  );
  const allowed = {
    extension: [],
    ok: [],
    problem: [],
    lease: [],
    claimOk: ["handoff"],
    handoff: ["target", "submissionId", "nativeIdempotencyKey", "correlationMarker"],
    target: ["agentId", "runtimeId", "workspaceId"],
  };
  const protectedFields = [
    "handoff",
    "target",
    "submissionId",
    "nativeIdempotencyKey",
    "correlationMarker",
    "agentId",
    "runtimeId",
    "workspaceId",
    "tenantId",
    "proof",
    "callback_token",
    "callback_url",
  ];
  const nonClaim = [pending, example("inspect-not-found")];
  for (const field of protectedFields) {
    for (const [context, permitted] of Object.entries(allowed)) {
      if (!permitted.includes(field))
        assert.equal(defs[context].properties[field], false, `${context} must forbid ${field}`);
    }
    const grant = { [field]: claim[field] ?? handoff[field] ?? handoff.target[field] ?? true };
    for (const value of nonClaim) {
      assert.ok(
        !matches(result(), { ...value, ...grant }) &&
          !matches(result(), { ...value, future: [{ nested: grant }] }),
        `no ${field} in response extensions`,
      );
    }
  }
}

function checkObserverSchema() {
  const { scope, attempt } = documents.get("observer-projection.schema.json").$defs;
  assert.deepEqual(scope.properties.generation, generationRule, "observer generation");
  assert.ok(attempt.required.includes("binding"), "required native attempt binding");
  const binding = attempt.properties.binding;
  assert.equal(binding.type, "object");
  assert.equal(binding.additionalProperties, false);
  assert.deepEqual([...binding.required].sort(), [...bindingFields].sort());
  keysAre(binding.properties, bindingFields);
  for (const field of bindingFields) assert.deepEqual(binding.properties[field], uuidRule);
}

function checkObserver(name, purpose) {
  const pair = example(`observer-${name}`);
  keysAre(pair, ["checkedAt", "request", "response"]);
  const { request, response, checkedAt } = pair;
  assert.ok(
    matches(reference("observer-projection", "request"), request),
    `${name} observer request`,
  );
  assert.ok(
    matches(reference("observer-projection", "response"), response),
    `${name} observer response`,
  );
  assert.equal(request.purpose, purpose);
  assert.equal(response.purpose, purpose);
  assert.equal(request.enrollmentId, enrollment.enrollmentId);
  assert.equal(response.enrollmentId, request.enrollmentId);
  assert.deepEqual(response.scope, request.scope, `${name} exact observer scope`);
  const { scope } = response;
  for (const field of bindingFields)
    assert.equal(scope[field], claim.handoff.target[field], `target ${field}`);
  assert.equal(scope.installationId, enrollment.installationId);
  assert.equal(scope.leaseId, claim.lease.leaseId);
  assert.ok(
    response.snapshotConsistent && response.complete && !response.truncated,
    "complete primary snapshot",
  );
  const observed = Date.parse(response.observedAt);
  const now = Date.parse(checkedAt);
  const until = Date.parse(response.validUntil);
  assert.ok(
    utc.test(checkedAt) && observed <= now && now < until && until - observed <= 30000,
    "fresh observer snapshot",
  );
  if (purpose === "admission") {
    const a = response.admission;
    const free = name === "free";
    assert.equal(scope.generation, free ? agent.input.generation : pending.lease.generation);
    assert.equal(a.eligible, free, "admission eligibility");
    assert.equal(a.reason, free ? "free" : "agent_at_capacity");
    assert.equal(a.runningTaskCount < a.agentLimit, free, "per-agent capacity");
    assert.ok(a.activeRuntimeTaskCount >= a.runningTaskCount);
    assert.ok(
      a.runtimeAgentLimit === null || a.activeRuntimeTaskCount < a.runtimeAgentLimit,
      "runtime capacity",
    );
    const heartbeat = Date.parse(a.heartbeatAt);
    assert.ok(heartbeat <= observed && now - heartbeat <= 30000, "fresh heartbeat");
    assert.ok(a.online && a.serializationFenceClear && a.cleanupClosed, "native admission gates");
    if (free) assert.equal(now, Date.parse(agent.occurred_at), "immediate pre-claim observation");
    return;
  }
  const lineage = response.lineage;
  assert.equal(scope.generation, claim.lease.generation);
  assert.equal(scope.submissionId, claim.handoff.submissionId);
  assert.equal(scope.marker, claim.handoff.correlationMarker);
  assert.equal(lineage.marker, scope.marker);
  assert.equal(lineage.leaderRunId, enrollment.runId);
  assert.equal(lineage.sourceTaskId, enrollment.runId, "native comment source task");
  assert.equal(lineage.commentId, scope.commentId);
  assert.equal(lineage.triggerCommentId, scope.commentId, "exact worker comment trigger");
  const late = name === "quarantined-late-retry";
  assert.equal(lineage.unresolvedRetryProducer, late);
  assert.equal(lineage.quarantined, late);
  assert.equal(lineage.closed, !late, "unresolved producer cannot close");
  assert.ok(lineage.promotionClosed && lineage.followUpClosed);
  assert.equal(lineage.attempts.length, 2);
  const [first, child] = lineage.attempts;
  assert.equal(first.taskId, lineage.workerRunId);
  assert.equal(first.retryOfTaskId, null);
  assert.equal(first.attempt, 1);
  assert.equal(first.state, "failed");
  assert.equal(first.reason, late ? "timeout" : "skill_bundle_unavailable");
  if (!late) assert.equal(first.startedAt, null, "skill resolution precedes launch");
  assert.equal(child.retryOfTaskId, first.taskId, "native retry link");
  assert.notEqual(child.taskId, first.taskId);
  assert.equal(child.attempt, 2);
  assert.equal(child.state, "completed");
  assert.ok(Date.parse(first.completedAt) <= Date.parse(child.startedAt));
  // These two examples have same-binding retries; other native bindings must still be projected.
  const binding = Object.fromEntries(bindingFields.map((field) => [field, scope[field]]));
  for (const attempt of lineage.attempts) {
    assert.deepEqual(attempt.binding, binding, `${name} attempt ${attempt.attempt} binding`);
    assert.equal(attempt.maxAttempts, 2);
    assert.ok(attempt.deliveryClosed && attempt.cleanupClosed);
    assert.ok(Date.parse(attempt.completedAt) <= observed);
    if (attempt.startedAt)
      assert.ok(Date.parse(attempt.startedAt) <= Date.parse(attempt.completedAt));
  }
}

checkRules();
checkManifest();
checkApi();
checkAuthority();
checkResults();
checkObserverSchema();
for (const name of ["free", "at-cap"]) checkObserver(name, "admission");
for (const name of ["closed-lineage", "quarantined-late-retry"]) checkObserver(name, "lineage");
assert.deepEqual(used, new Set(examples.keys()), "every example must have a validation case");
console.log(
  `Validated ${operations.length} hooks, ${documents.size} schemas, ${examples.size} fixtures, Ed25519 proofs, hook HMAC, observer invariants and v1 additive compatibility.`,
);
