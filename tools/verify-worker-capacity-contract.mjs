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
  }
}
for (const file of fs.readdirSync(root)) {
  if (file.startsWith("example-") && file.endsWith(".json")) {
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
    if (schema.contains !== undefined) {
      const count = value.filter((item) =>
        matches(schema.contains, item, document, depth + 1),
      ).length;
      if (count < (schema.minContains ?? 1)) return false;
      if (schema.maxContains !== undefined && count > schema.maxContains) return false;
    }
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
const consumeKey = "lease_consume_send";
const consumeRoute = "/helper/v1/lease-consume-send";
const proofTuple = [
  "enrollmentId",
  "installationId",
  "workspaceId",
  "issueId",
  "agentId",
  "runId",
  "keyId",
];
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
    "observer authority":
      "Observer authority comes from an immutable operator-approved fixture target, never from `enrollmentId` or live task enrollment.",
    "pre-claim admission":
      "Pre-claim admission requires neither a leader turn nor a live enrollment.",
    "historical readback":
      "Scoped read-only lineage remains available after leader termination or enrollment revocation and cannot grant, renew or extend agent permissions.",
    "receipt-independent recovery":
      "Bind recovery to the recorded owner, target, submission, marker and native source and trigger, not to receipt availability.",
    "optional comment selector":
      "`commentId` is an optional selector; native correlation MUST work without a supplied receipt or comment selector.",
    "transitive retries":
      "The observer MUST traverse every transitively linked `retry_of_task_id` row internally, including deferred rows and unexpected bindings.",
    "native attempt binding":
      "Every projected attempt binding MUST equal the authorized worker scope.",
    "scoped non-closure":
      'An out-of-scope descendant or other unprovable closure returns only `{"closed":false}` as lineage, without foreign identifiers, bindings, attempts, counts, states, reasons or topology.',
    "no pruning":
      "Never export foreign lineage, prune a descendant into absence or certify closure from a visible subset.",
    "managed adoption":
      "Adopt a managed handoff only with persisted send consumption and unambiguous native provenance.",
    "helper-only consume":
      "`lease_consume_send` is a private helper-only operation, not an advertised hook or a panel or model-callable permit; keep the five advertised hooks unchanged.",
    "send deadline":
      "At claim issuance set a nonextendable `sendDeadlineAt` strictly after issuance and no later than either enrollment expiry or claim proof expiry.",
    "send authority":
      "Reject at the deadline, on revocation or when live claimant authority cannot be confirmed; readiness expiry and receipt are not substitutes.",
    "send CAS":
      "Atomically consume the unspent authorization on the still-held persisted claim using the original claim input generation and submission, without changing lease generation.",
    "definite send":
      "Only a definite HTTP 200 success bound to the fresh invocation ID, made while trusted sender time is strictly before `sendDeadlineAt` immediately before writing, permits that invocation to make one native call, with retries and redirect replay disabled.",
    "grant replay":
      "Reusing the original grant cannot spend it again, including after restart or through another sender instance.",
    "send uncertainty":
      "A lost consume reply or crash after consumption and before sending never permits rearming or release based on elapsed time or absence alone.",
    "sender redaction":
      "The trusted helper exposes only sanitized status to the model, never raw handoff material or native CLI retry guidance.",
    "send denial":
      'Any mismatched, consumed, expired, revoked or unprovable grant, or an ambiguous consume result, returns only generic non-2xx `{"error":"request_failed"}` and never authorizes a native call.',
    "claim refusal precedence":
      "Compare supplied generation first (`stale_generation`), then prior consumption (`claim_consumed`), then nonready, cancelled, released-unclaimed, expired or untrustworthy readiness (`not_ready`).",
    "MCP error redaction":
      "The task-isolated helper/client MUST replace all raw MCP transport, protocol and tool errors with one generic safe failure before exposing anything to the model.",
    "helper consume pre-lookup":
      "Pre-lookup validation covers only helper ingress shape, the closed helper request, the proof transcript and signature, audience, operation, arguments digest, active non-revoked enrollment, live claimant binding and authority, and operation scope.",
    "helper consume no pre-lookup lookup":
      "It atomically consumes the single-use enrollment nonce durably across restart/replicas before any protected lookup and never resolves a lease or persists a claim comparison.",
    "helper consume persisted ordering":
      "Only after pre-lookup validation succeeds, resolve the unique persisted claim by validated tenant/workspace/issue/leaseId and authenticated original claimant leader run; never look it up by submission or invocation.",
    "helper consume comparison":
      "Require that claim to be still-held, `handoff_unconfirmed`, unspent and owned by that authenticated original claimant leader run, with its persisted granted target, marker, key, intent fingerprint, original claim input generation and submission, live non-revoked claimant authority and trusted `now < sendDeadlineAt`; compare the supplied `generation`, `submissionId` and fresh `invocationId` only against those persisted values.",
    "helper consume CAS":
      "After lookup and comparison, in one durable guarded CAS that does not change lease state or generation, consume the unspent authorization and bind it to that fresh `invocationId`.",
    "helper consume generic denial":
      'Absence, foreign or other-run claim, mismatch, prior consumption, revocation, expiry, deadline reached or failed CAS returns the same generic 403 `{"error":"request_failed"}` with no business result, protected output, native call or rearm.',
    "producer six-field":
      "The service producer MUST emit only that closed six-field `sendConsumeOkProducer` object with no extensions, arrays or additional properties.",
    "tolerant client decoding":
      "Clients MUST keep tolerant additive decoding of unknown safe fields with `sendConsumeOk`/`lease_consume_send`, ignoring them as authority and never rejecting future additive non-protected fields; any missing, mismatched or unknown outcome/code, or any protected or grant field anywhere in the response, fails closed and never authorizes a native call.",
    "producer compatibility":
      "The producer's closed six-field `sendConsumeOkProducer` success limit and clients' tolerant additive decoding of `sendConsumeOk`/`lease_consume_send` are distinct obligations: emitting extra fields from the service or narrowing the tolerant client schema is a compatibility violation.",
    "helper request closed":
      "The closed helper arguments are exactly `issueId`, `leaseId`, `generation`, `submissionId` and `invocationId`; the closed helper request adds only `proof`, and both objects forbid every additional property.",
    "K1 audience isolation":
      "The v1 proof audience and transcript bind only the five advertised hooks and this private helper operation; browser audiences, operations and proofs never interchange and are not accepted here.",
    "active lineage adoption":
      "After a lost acknowledgement, a verified in-scope active native run may instead return the scoped `activeLineage` confirmation: `adoptionConfirmed: true`, a known nonterminal `activeState` (`queued`, `deferred`, `dispatched`, `running` or `waiting_local_directory`), `activeTaskId` matching exactly one projected attempt with that state and the authorized worker binding, `attempts` containing only known terminal attempts and known nonterminal attempts with every binding equal to the authorized worker scope, `unresolvedRetryProducer: false`, `quarantined: false` and `closed: false`.",
    "active lineage adoption only":
      "It confirms adoption into `delegated` only and never authorizes release, frees the slot, substitutes for terminal closure or permits a second submission.",
    "foreign/quarantined nonclosure":
      'Foreign, ambiguous, unreadable, unknown-state, quarantined or unresolved-producer lineage returns only generic `nonClosure` (`{"closed":false}`), even when a visible active or terminal successor exists.',
    "closed lineage exclusive": "`closed: true` remains exclusive to `closedLineage`.",
    "late retry active denied":
      "an unresolved producer never yields `activeLineage` or `closedLineage`, even when a visible successor is active or terminal",
    "send deadline before write":
      "The sender MUST recheck trusted time strictly before `sendDeadlineAt` immediately before writing any native request; a consume success delivered or acted on at or after the deadline, or any unprovable trusted clock or authority state, makes zero native calls, reports only generic `request_failed` and retains any consumed claim without rearm or release.",
    "send transport":
      'The single native call MUST be one direct HTTPS `POST /api/issues/{issueId}/comments` to the verified pinned host, authenticated only by the task\'s own assignment-turn `MULTICA_TOKEN` (`mat_` bearer token), with matching `X-Workspace-ID`, `Content-Type: application/json`, `Idempotency-Key: <persisted nativeIdempotencyKey>` and JSON body `{"content": "<trusted sender-rendered one root inline mention of exactly the granted worker plus marker>"}`.',
    "send transport one-shot":
      "The helper MUST issue this native POST through a helper-owned one-shot HTTPS transport that writes exactly one request, uses a fresh non-reusable connection and non-rewindable body, validates TLS, and never follows redirects, retries, reuses a connection or rewinds or replays the body; any automatic resend is a second native submission.",
    "send transport no CLI":
      "Never use `multica issue comment add`, `cli.NewAPIClient` or the Go default `http.Client`: pinned v0.16.1",
    "send acknowledgement 201":
      "Only a fresh HTTP 201 Created response matching the exact issue, agent author, source task, root comment/type, rendered content and marker is a candidate acknowledgement; any 200 (including `Idempotent-Replayed: true`), 3xx, other status, malformed, mismatched, timed-out or unreadable response, or automatic replay is ambiguous and never authorizes another call.",
    "send capability gap":
      "If the approved host or installed helper runtime cannot establish this task-authenticated one-shot no-replay transport, record the exact capability gap and make zero live native calls; do not assume compliance.",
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
  assert.deepEqual(
    hooks.map((hook) => hook.key).sort(),
    [...operations].sort(),
    "five advertised hooks only",
  );
  assert.ok(!hooks.some((hook) => hook.key === consumeKey), "consume not an advertised hook");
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
  assert.ok(
    !Object.keys(api.paths).some((path) => path.startsWith("/hooks/") && path.includes("consume")),
    "helper route not a hook",
  );
  keysAre(api.paths, [...operations.map(route), consumeRoute]);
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
  const validConsume = {
    version: 1,
    outcome: "ok",
    invocationId: "10000000-0000-4000-8000-000000000019",
    leaseId: "10000000-0000-4000-8000-000000000009",
    generation: 1,
    submissionId: "10000000-0000-4000-8000-000000000010",
  };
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
    assert.ok(!matches(result(key), validConsume), `${key} no consume result`);
  }
  keysAre(api.paths[consumeRoute], ["post"]);
  const helper = api.paths[consumeRoute].post;
  assert.equal(helper.operationId, consumeKey);
  assert.equal(helper["x-helper-only"], true, "helper route must be helper-only");
  assert.deepEqual(helper["x-required-trigger"], ["helper"], "helper trigger");
  assert.deepEqual(helper["x-required-actor"], ["helper"], "helper actor");
  assert.equal(
    helper["x-required-authority"],
    "trusted-task-local-sender-enrolled-original-claimant",
    "helper authority",
  );
  assert.equal(helper.parameters, undefined, "helper route has no host hook headers");
  assert.deepEqual(helper.requestBody, {
    required: true,
    content: media(input(`${consumeKey}_helper`)),
  });
  keysAre(helper.responses, ["200", ...failures]);
  assert.deepEqual(
    helper.responses[200].content,
    media(reference("lease-result", "sendConsumeOkProducer")),
    "helper producer response schema",
  );
  for (const status of failures)
    assert.deepEqual(helper.responses[status], {
      $ref: `#/components/responses/Failure${status}`,
    });
  for (const code of new Set([...Object.values(codes).flat(), "unknown"])) {
    assert.ok(
      !matches(result(consumeKey), { version: 1, outcome: "problem", code, future: true }),
      `helper problem ${code}`,
    );
  }
  assert.ok(!matches(result(consumeKey), claim), "helper cannot return claim grant");
  assert.ok(!matches(result(consumeKey), pending), "helper cannot return a lease");
  assert.ok(matches(result(consumeKey), validConsume), "helper ok result");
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

function verifyProof({ proof, args, occurredAt, operation, key }) {
  assert.equal(proof.operation, operation);
  assert.equal(proof.audience, "worker-capacity-hook-v1");
  assert.ok(
    enrollment.allowedOperations.includes(proof.operation),
    `enrollment allows ${proof.operation}`,
  );
  assert.equal(args.issueId, proof.issueId, "proof argument issue");
  for (const field of proofTuple)
    assert.equal(proof[field], enrollment[field], `enrolled ${field}`);
  const issued = Date.parse(proof.issuedAt);
  const expires = Date.parse(proof.expiresAt);
  const delivered = Date.parse(occurredAt);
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
    ...proofTuple.map((field) => proof[field]),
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

function checkProof(delivery, key) {
  const { proof, ...args } = delivery.input;
  assert.equal(delivery.actor.id, enrollment.agentId);
  assert.equal(delivery.actor.type, "agent");
  assert.equal(delivery.trigger, "agent");
  assert.equal(proof.operation, delivery.hook_key);
  verifyProof({ proof, args, occurredAt: delivery.occurred_at, operation: delivery.hook_key, key });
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
  const launchProof = documents.get("launch-proof.schema.json");
  assert.ok(launchProof.properties.operation.enum.includes(consumeKey), "proof consume operation");
  assert.ok(
    launchProof.$defs.enrollment.properties.allowedOperations.items.enum.includes(consumeKey),
    "enrollment consume operation",
  );
  assert.ok(
    enrollment.allowedOperations.includes(consumeKey),
    "enrollment allows helper-only consume",
  );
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
  assert.ok(
    !matches(envelope(), {
      ...agent,
      hook_key: consumeKey,
      input: example("send-consume-ok").request,
    }),
    "consume operation cannot be delivered as a hook",
  );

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

function checkManagedSend() {
  const ok = example("send-consume-ok");
  const replay = example("send-consume-replay-denied");
  const revoked = example("send-consume-revoked");
  const late = example("send-consume-late-dispatch");
  const defs = documents.get("lease-result.schema.json").$defs;
  const operationDefs = documents.get("lease-operation.schema.json").$defs;
  const handoff = claim.handoff;
  const successFields = [
    "version",
    "outcome",
    "invocationId",
    "leaseId",
    "generation",
    "submissionId",
  ];
  const consumeArgs = ["issueId", "leaseId", "generation", "submissionId", "invocationId"];

  for (const [name, fields, withProof] of [
    ["lease_consume_send", consumeArgs, false],
    ["lease_consume_send_helper", [...consumeArgs, "proof"], true],
  ]) {
    const shape = operationDefs[name];
    assert.equal(shape.type, "object", `${name} helper request object`);
    assert.equal(shape.additionalProperties, false, `${name} helper request closed`);
    keysAre(shape.properties, fields, `${name} helper request shape`);
    assert.deepEqual(
      [...shape.required].sort(),
      [...fields].sort(),
      `${name} helper request required`,
    );
    for (const field of ["issueId", "leaseId", "submissionId", "invocationId"]) {
      assert.deepEqual(shape.properties[field], uuidRule, `${name} ${field}`);
    }
    assert.deepEqual(shape.properties.generation, generationRule, `${name} generation`);
    if (withProof) {
      assert.equal(shape.properties.proof.$ref, "launch-proof.schema.json", `${name} proof ref`);
      assert.deepEqual(
        shape.properties.proof.properties,
        { operation: { const: consumeKey } },
        `${name} proof operation`,
      );
    }
  }
  assert.ok(
    !Object.hasOwn(operationDefs.lease_consume_send.properties, "proof"),
    "helper arguments closed to proof",
  );

  const producer = defs.sendConsumeOkProducer;
  assert.ok(producer, "producer success schema");
  assert.equal(producer.type, "object", "producer success object");
  assert.equal(producer.additionalProperties, false, "producer success closed to six fields");
  assert.deepEqual(
    [...producer.required].sort(),
    [...successFields].sort(),
    "producer success requires exactly six fields",
  );
  keysAre(producer.properties, successFields, "producer success six-field shape");
  for (const field of successFields) {
    assert.deepEqual(
      producer.properties[field],
      defs.sendConsumeOk.properties[field],
      `producer success ${field} type`,
    );
  }
  assert.deepEqual(
    defs.lease_consume_send,
    { $ref: "#/$defs/sendConsumeOk" },
    "tolerant consume result reference",
  );
  assert.deepEqual(
    defs.sendConsumeOk.additionalProperties,
    { $ref: "#/$defs/sendConsumeExtension" },
    "tolerant consume decoding",
  );
  assert.deepEqual(
    defs.sendConsumeExtension.additionalProperties,
    { $ref: "#/$defs/sendConsumeExtension" },
    "recursive consume extension",
  );
  assert.deepEqual(
    defs.sendConsumeExtension.items,
    { $ref: "#/$defs/sendConsumeExtension" },
    "array consume extension",
  );

  const pairKeys = {
    "send-consume-ok": ["occurredAt", "dispatchCheckedAt", "request", "response", "dispatch"],
    "send-consume-replay-denied": ["occurredAt", "request", "response", "dispatch"],
    "send-consume-revoked": ["occurredAt", "revokedAt", "request", "response", "dispatch"],
    "send-consume-late-dispatch": [
      "occurredAt",
      "dispatchCheckedAt",
      "request",
      "response",
      "dispatch",
      "helperFailure",
    ],
  };
  for (const [name, pair] of [
    ["send-consume-ok", ok],
    ["send-consume-replay-denied", replay],
    ["send-consume-revoked", revoked],
    ["send-consume-late-dispatch", late],
  ]) {
    keysAre(pair, pairKeys[name], `${name} pair`);
    assert.ok(utc.test(pair.occurredAt), `${name} UTC clock`);
    for (const field of ["dispatchCheckedAt", "revokedAt"]) {
      if (Object.hasOwn(pair, field)) {
        assert.ok(utc.test(pair[field]), `${name} ${field} UTC`);
      }
    }
    assert.ok(matches(input(`${consumeKey}_helper`), pair.request), `${name} helper input`);
    const { proof, ...args } = pair.request;
    assert.ok(matches(input(consumeKey), args), `${name} consume args`);
    assert.ok(!matches(input(`${consumeKey}_helper`), args), `${name} consume proof required`);
    assert.equal(args.issueId, agent.input.issueId, `${name} consume issue`);
    assert.equal(args.leaseId, agent.input.leaseId, `${name} consume lease`);
    assert.equal(args.generation, agent.input.generation, `${name} consume claim input generation`);
    assert.notEqual(
      args.generation,
      claim.lease.generation,
      `${name} consume not result generation`,
    );
    assert.equal(args.submissionId, claim.handoff.submissionId, `${name} consume submission`);
    assert.ok(proof, `${name} consume proof`);
    assert.equal(proof.operation, consumeKey, `${name} consume operation`);
    assert.equal(proof.issueId, args.issueId, `${name} consume proof issue`);
    assert.equal(proof.agentId, enrollment.agentId, `${name} consume enrolled agent`);
    assert.equal(proof.runId, enrollment.runId, `${name} consume leader run`);
    assert.ok(
      pair.dispatch &&
        typeof pair.dispatch.authorized === "boolean" &&
        Number.isSafeInteger(pair.dispatch.nativeCalls) &&
        pair.dispatch.nativeCalls >= 0,
      `${name} dispatch decision`,
    );
  }

  function checkSuccess(pair, name) {
    assert.ok(
      matches(result(consumeKey), pair.response) && matches(result(), pair.response),
      `${name} result`,
    );
    assert.ok(
      matches(reference("lease-result", "sendConsumeOkProducer"), pair.response),
      `${name} producer six-field success`,
    );
    keysAre(pair.response, successFields, `${name} consume success shape`);
    assert.equal(pair.response.version, 1, `${name} consume version`);
    assert.equal(pair.response.outcome, "ok", `${name} consume outcome`);
    assert.equal(
      pair.response.invocationId,
      pair.request.invocationId,
      `${name} consume invocation echo`,
    );
    assert.equal(pair.response.leaseId, pair.request.leaseId, `${name} consume lease echo`);
    assert.equal(
      pair.response.generation,
      pair.request.generation,
      `${name} consume generation echo`,
    );
    assert.equal(
      pair.response.submissionId,
      pair.request.submissionId,
      `${name} consume submission echo`,
    );
    assert.equal(
      pair.response.generation,
      agent.input.generation,
      `${name} consume preserves input generation`,
    );
    assert.notEqual(
      pair.response.generation,
      claim.lease.generation,
      `${name} consume never changes lease generation`,
    );
    assert.ok(
      !matches(reference("lease-result", "sendConsumeOkProducer"), {
        ...pair.response,
        future: [{ ok: true }],
      }),
      `${name} producer success closed to extra fields`,
    );
    assert.ok(
      matches(result(consumeKey), { ...pair.response, future: [{ ok: true }] }),
      "additive consume response",
    );
  }
  checkSuccess(ok, "send-consume-ok");
  checkSuccess(late, "send-consume-late-dispatch");

  const protectedFields = [
    "handoff",
    "target",
    "nativeIdempotencyKey",
    "correlationMarker",
    "agentId",
    "runtimeId",
    "workspaceId",
    "tenantId",
    "proof",
    "callback_token",
    "callback_url",
    "sendDeadlineAt",
    "lease",
    "code",
    "submissionId",
  ];
  for (const field of protectedFields) {
    assert.equal(
      defs.sendConsumeExtension.properties[field],
      false,
      `consume extension must forbid ${field}`,
    );
    const leaked =
      field === "submissionId"
        ? handoff.submissionId
        : (claim[field] ?? handoff[field] ?? handoff.target[field] ?? true);
    assert.ok(
      !matches(result(consumeKey), { ...ok.response, future: [{ [field]: leaked }] }) &&
        !matches(reference("lease-result", "sendConsumeOkProducer"), {
          ...ok.response,
          future: [{ [field]: leaked }],
        }),
      `no ${field} in consume extension`,
    );
  }
  for (const field of protectedFields.filter((name) => name !== "submissionId")) {
    assert.equal(
      defs.sendConsumeOk.properties[field],
      false,
      `consume success must forbid ${field}`,
    );
    const leaked = claim[field] ?? handoff[field] ?? handoff.target[field] ?? true;
    assert.ok(
      !matches(result(consumeKey), { ...ok.response, [field]: leaked }),
      `consume success must forbid ${field}`,
    );
  }
  assert.ok(
    !matches(result(consumeKey), { ...ok.response, lease: pending.lease }),
    "consume is not a lease",
  );
  assert.ok(
    !matches(result("lease_claim"), ok.response),
    "consume result is not a claim hook result",
  );

  const issued = Date.parse(claim.lease.updatedAt);
  assert.ok(utc.test(claim.handoff.sendDeadlineAt), "claim send deadline UTC");
  const deadline = Date.parse(claim.handoff.sendDeadlineAt);
  assert.ok(issued < deadline, "claim send deadline after issuance");
  assert.ok(
    deadline <= Date.parse(enrollment.expiresAt),
    "claim send deadline bounded by enrollment expiry",
  );
  assert.ok(
    deadline <= Date.parse(agent.input.proof.expiresAt),
    "claim send deadline bounded by claim proof expiry",
  );
  assert.ok(
    issued < Date.parse(ok.occurredAt) && Date.parse(ok.occurredAt) < deadline,
    "consume success before send deadline",
  );
  assert.ok(
    Date.parse(ok.occurredAt) < Date.parse(ok.dispatchCheckedAt) &&
      Date.parse(ok.dispatchCheckedAt) < deadline,
    "dispatch check before send deadline",
  );
  assert.deepEqual(
    ok.dispatch,
    { authorized: true, nativeCalls: 1 },
    "send-consume-ok dispatch is authorized once",
  );
  assert.ok(
    Date.parse(ok.occurredAt) < Date.parse(replay.occurredAt) &&
      Date.parse(replay.occurredAt) < deadline,
    "consume replay before send deadline",
  );
  assert.deepEqual(
    replay.dispatch,
    { authorized: false, nativeCalls: 0 },
    "replay never authorizes a native call",
  );
  keysAre(replay.response, ["status", "body"], "replay response wrapper");
  assert.equal(replay.response.status, 403, "replay generic status");
  assert.ok(matches(result("failure"), replay.response.body), "replay generic failure");
  assert.ok(!matches(result(consumeKey), replay.response.body), "replay cannot be success");
  assert.ok(!matches(result(), replay.response.body), "replay body is not a business result");

  const revokedAt = Date.parse(revoked.revokedAt);
  const revokedIssued = Date.parse(revoked.request.proof.issuedAt);
  assert.ok(
    issued < revokedIssued &&
      revokedIssued < revokedAt &&
      revokedAt < Date.parse(revoked.occurredAt) &&
      Date.parse(revoked.occurredAt) < deadline,
    "valid unspent claim revoked before consume",
  );
  keysAre(revoked.response, ["status", "body"], "revoked response wrapper");
  assert.equal(revoked.response.status, 403, "revoked generic status");
  assert.ok(matches(result("failure"), revoked.response.body), "revoked generic failure");
  assert.ok(!matches(result(consumeKey), revoked.response.body), "revoked cannot be success");
  assert.ok(!matches(result(), revoked.response.body), "revoked body is not a business result");
  assert.deepEqual(
    revoked.dispatch,
    { authorized: false, nativeCalls: 0 },
    "revoked consume never authorizes a native call",
  );

  assert.ok(
    Date.parse(late.occurredAt) < deadline,
    "late dispatch consume response before send deadline",
  );
  assert.ok(Date.parse(late.dispatchCheckedAt) >= deadline, "late dispatch reaches send deadline");
  assert.deepEqual(
    late.dispatch,
    { authorized: false, nativeCalls: 0 },
    "late dispatch never authorizes a native call",
  );
  keysAre(late.helperFailure, ["status", "body"], "late dispatch helper failure wrapper");
  assert.equal(late.helperFailure.status, 403, "late dispatch helper generic status");
  assert.ok(
    matches(result("failure"), late.helperFailure.body),
    "late dispatch helper generic failure",
  );
  assert.ok(
    !matches(result(), late.helperFailure.body),
    "late dispatch helper failure is not a business result",
  );

  const proofs = [
    agent.input.proof,
    receipt.input.proof,
    ok.request.proof,
    replay.request.proof,
    revoked.request.proof,
    late.request.proof,
  ];
  assert.equal(
    new Set(proofs.map((proof) => proof.nonce)).size,
    proofs.length,
    "distinct proof nonces",
  );
  const invocations = [
    panel.invocation_id,
    agent.invocation_id,
    receipt.invocation_id,
    ok.request.invocationId,
    replay.request.invocationId,
    revoked.request.invocationId,
    late.request.invocationId,
  ];
  assert.equal(new Set(invocations).size, invocations.length, "distinct invocation IDs");
  assert.notEqual(
    ok.request.invocationId,
    replay.request.invocationId,
    "fresh replay invocation ID",
  );
  const publicKey = createPublicKey({
    format: "jwk",
    key: { kty: "OKP", crv: "Ed25519", x: enrollment.publicKey },
  });
  for (const pair of [ok, replay, revoked, late]) {
    const { proof, ...args } = pair.request;
    verifyProof({
      proof,
      args,
      occurredAt: pair.occurredAt,
      operation: consumeKey,
      key: publicKey,
    });
  }
  const consumeExamples = [...examples.entries()].filter(([name]) =>
    name.startsWith("send-consume-"),
  );
  const serviceSuccesses = consumeExamples.filter(([, pair]) =>
    matches(result(consumeKey), pair.response),
  );
  assert.deepEqual(
    serviceSuccesses.map(([name]) => name).sort(),
    ["send-consume-late-dispatch", "send-consume-ok"],
    "original grant replay cannot succeed",
  );
  const dispatchable = consumeExamples
    .filter(([, pair]) => pair.dispatch?.authorized === true)
    .map(([name]) => name);
  assert.deepEqual(dispatchable, ["send-consume-ok"], "only send-consume-ok may dispatch");
  const { sendDeadlineAt, ...withoutDeadline } = handoff;
  assert.ok(sendDeadlineAt, "claim handoff has sendDeadlineAt");
  assert.ok(
    !matches(result("lease_claim"), { ...claim, handoff: withoutDeadline }),
    "claim success requires send deadline",
  );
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
  assert.ok(utc.test(handoff.sendDeadlineAt), "claim send deadline UTC");
  assert.ok(
    Date.parse(claim.lease.updatedAt) < Date.parse(handoff.sendDeadlineAt),
    "claim send deadline after issuance",
  );
  const { sendDeadlineAt, ...withoutSendDeadline } = handoff;
  assert.ok(
    !matches(result("lease_claim"), { ...claim, handoff: withoutSendDeadline }),
    "claim success requires send deadline",
  );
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
    handoff: [
      "target",
      "submissionId",
      "nativeIdempotencyKey",
      "correlationMarker",
      "sendDeadlineAt",
    ],
    target: ["agentId", "runtimeId", "workspaceId"],
    sendConsumeOk: ["submissionId"],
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
    "sendDeadlineAt",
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
  const schema = documents.get("observer-projection.schema.json");
  const {
    request,
    response,
    scope,
    closedLineage,
    activeLineage,
    nonClosure,
    attempt,
    activeAttempt,
    purposeScope,
  } = schema.$defs;
  for (const [label, node] of [
    ["request", request],
    ["response", response],
  ]) {
    assert.ok(
      !("enrollmentId" in node.properties),
      `${label} observer enrollmentId authority shortcut`,
    );
    assert.ok(
      !node.required.includes("enrollmentId"),
      `${label} observer enrollmentId authority shortcut`,
    );
  }
  assert.ok(!("enrollmentId" in scope.properties), "observer enrollmentId authority shortcut");
  assert.ok(
    request.allOf?.some((entry) => entry.$ref === "#/$defs/purposeScope"),
    "observer request purpose scope",
  );
  assert.ok(
    response.allOf?.some((entry) => entry.$ref === "#/$defs/purposeScope"),
    "observer response purpose scope",
  );
  assert.ok(purposeScope, "observer purpose scope");
  assert.deepEqual(scope.properties.generation, generationRule, "observer generation");
  for (const field of [...bindingFields, "leaderRunId"]) {
    assert.equal(scope.properties[field].type, "string", `observer scope ${field}`);
    assert.equal(scope.properties[field].format, "uuid", `observer scope ${field}`);
  }
  assert.deepEqual(
    [...scope.required].sort(),
    ["installationId", ...bindingFields].sort(),
    "observer scope required",
  );

  for (const [label, node] of [
    ["attempt", attempt],
    ["active attempt", activeAttempt],
  ]) {
    assert.ok(node, `observer ${label} schema`);
    assert.ok(node.required.includes("binding"), `required ${label} binding`);
    const binding = node.properties.binding;
    assert.equal(binding.type, "object", `${label} binding object`);
    assert.equal(binding.additionalProperties, false, `${label} binding closed`);
    assert.deepEqual(
      [...binding.required].sort(),
      [...bindingFields].sort(),
      `${label} binding required`,
    );
    keysAre(binding.properties, bindingFields, `${label} binding fields`);
    for (const field of bindingFields) {
      assert.deepEqual(binding.properties[field], uuidRule, `${label} binding ${field}`);
    }
  }
  keysAre(
    activeAttempt.properties,
    ["taskId", "binding", "attempt", "maxAttempts", "state", "retryOfTaskId", "startedAt"],
    "active attempt fields",
  );
  assert.deepEqual(
    [...activeAttempt.required].sort(),
    ["attempt", "binding", "maxAttempts", "retryOfTaskId", "startedAt", "state", "taskId"],
    "active attempt required",
  );
  assert.equal(activeAttempt.additionalProperties, false, "active attempt closed shape");
  assert.deepEqual(
    activeAttempt.properties.state.enum,
    ["queued", "deferred", "dispatched", "running", "waiting_local_directory"],
    "active attempt nonterminal states",
  );
  assert.deepEqual(activeAttempt.properties.taskId, uuidRule, "active attempt task ID");
  assert.deepEqual(
    activeAttempt.properties.retryOfTaskId.type,
    ["string", "null"],
    "active attempt retry parent",
  );
  assert.deepEqual(
    activeAttempt.properties.startedAt.type,
    ["string", "null"],
    "active attempt start",
  );

  assert.equal(closedLineage.properties.closed.const, true, "closed lineage closed");
  assert.equal(closedLineage.properties.quarantined.const, false, "closed lineage not quarantined");
  assert.equal(
    closedLineage.properties.unresolvedRetryProducer.const,
    false,
    "closed lineage settled producer",
  );
  assert.equal(closedLineage.properties.promotionClosed.const, true, "closed lineage promotion");
  assert.equal(closedLineage.properties.followUpClosed.const, true, "closed lineage follow-up");
  assert.ok(closedLineage.required.includes("attempts"), "closed lineage attempts");

  keysAre(
    activeLineage.properties,
    [
      "leaderRunId",
      "commentId",
      "marker",
      "sourceTaskId",
      "triggerCommentId",
      "workerRunId",
      "activeTaskId",
      "activeState",
      "attempts",
      "unresolvedRetryProducer",
      "quarantined",
      "adoptionConfirmed",
      "closed",
    ],
    "active lineage fields",
  );
  assert.deepEqual(
    [...activeLineage.required].sort(),
    [
      "activeState",
      "activeTaskId",
      "adoptionConfirmed",
      "attempts",
      "closed",
      "commentId",
      "leaderRunId",
      "marker",
      "quarantined",
      "sourceTaskId",
      "triggerCommentId",
      "unresolvedRetryProducer",
      "workerRunId",
    ],
    "active lineage required",
  );
  assert.equal(activeLineage.additionalProperties, false, "active lineage closed shape");
  assert.equal(
    activeLineage.properties.adoptionConfirmed.const,
    true,
    "active lineage adoption confirmed",
  );
  assert.equal(
    activeLineage.properties.closed.const,
    false,
    "active lineage never authorizes release",
  );
  assert.equal(activeLineage.properties.quarantined.const, false, "active lineage not quarantined");
  assert.equal(
    activeLineage.properties.unresolvedRetryProducer.const,
    false,
    "active lineage settled producer",
  );
  assert.ok(
    !Object.hasOwn(activeLineage.properties, "promotionClosed") &&
      !Object.hasOwn(activeLineage.properties, "followUpClosed"),
    "active lineage no closure authority",
  );
  assert.deepEqual(
    activeLineage.properties.activeState.enum,
    ["queued", "deferred", "dispatched", "running", "waiting_local_directory"],
    "active lineage nonterminal states",
  );
  assert.deepEqual(
    activeLineage.properties.activeTaskId,
    {
      description:
        "Exactly one projected active attempt; its state must equal activeState and its binding must equal the authorized worker scope.",
      type: "string",
      format: "uuid",
    },
    "active lineage active task",
  );
  assert.deepEqual(
    activeLineage.properties.attempts.items.oneOf.map((entry) => entry.$ref).sort(),
    ["#/$defs/activeAttempt", "#/$defs/attempt"].sort(),
    "active lineage attempt variants",
  );
  assert.deepEqual(
    activeLineage.properties.attempts.contains,
    { $ref: "#/$defs/activeAttempt" },
    "active lineage requires an active attempt",
  );

  keysAre(nonClosure.properties, ["closed"], "scoped non-closure only closed");
  assert.deepEqual(nonClosure.required, ["closed"], "scoped non-closure required closed");
  assert.equal(nonClosure.properties.closed.const, false, "scoped non-closure closed false");
  assert.equal(nonClosure.additionalProperties, false, "scoped non-closure closed shape");
  assert.deepEqual(
    schema.$defs.lineage.oneOf.map((entry) => entry.$ref).sort(),
    ["#/$defs/closedLineage", "#/$defs/activeLineage", "#/$defs/nonClosure"].sort(),
    "observer lineage variants",
  );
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
  assert.ok(
    !Object.hasOwn(request, "enrollmentId") && !Object.hasOwn(response, "enrollmentId"),
    `${name} observer enrollmentId authority shortcut`,
  );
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
    assert.ok(
      !Object.hasOwn(scope, "leaderRunId") &&
        !Object.hasOwn(scope, "submissionId") &&
        !Object.hasOwn(scope, "commentId") &&
        !Object.hasOwn(scope, "marker"),
      "pre-claim fixture authority",
    );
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
  assert.equal(scope.leaderRunId, agent.input.proof.runId, `${name} recorded owner run`);
  if (name === "quarantined-late-retry") {
    assert.deepEqual(lineage, { closed: false }, `${name} must return generic scoped non-closure`);
    for (const foreign of [
      "attempts",
      "taskId",
      "binding",
      "state",
      "reason",
      "quarantined",
      "activeTaskId",
      "activeState",
      "adoptionConfirmed",
      "workerRunId",
    ])
      assert.ok(!Object.hasOwn(lineage, foreign), `${name} scoped non-closure has no ${foreign}`);
    if (Object.hasOwn(scope, "commentId"))
      assert.equal(scope.commentId, receipt.input.commentId, `${name} supplied comment selector`);
    return;
  }
  assert.equal(lineage.marker, scope.marker);
  assert.equal(lineage.leaderRunId, scope.leaderRunId);
  assert.equal(lineage.leaderRunId, enrollment.runId);
  assert.equal(lineage.sourceTaskId, scope.leaderRunId, "native comment source task");
  assert.equal(lineage.triggerCommentId, lineage.commentId, "exact worker comment trigger");
  if (Object.hasOwn(scope, "commentId"))
    assert.equal(scope.commentId, lineage.commentId, `${name} supplied comment selector`);
  if (name === "closed-lineage" || name === "active-lineage")
    assert.ok(
      !Object.hasOwn(scope, "commentId"),
      "positive native correlation without receipt or comment selector",
    );
  assert.equal(lineage.commentId, receipt.input.commentId, "receipt comment");
  const binding = Object.fromEntries(bindingFields.map((field) => [field, scope[field]]));
  if (name === "closed-lineage") {
    assert.equal(lineage.closed, true, "closed lineage must be closed");
    assert.ok(lineage.promotionClosed && lineage.followUpClosed);
    assert.equal(lineage.unresolvedRetryProducer, false);
    assert.equal(lineage.quarantined, false);
    assert.equal(lineage.attempts.length, 2, "closed-lineage complete attempt lineage");
    const [first, child] = lineage.attempts;
    assert.equal(first.taskId, lineage.workerRunId);
    assert.equal(first.retryOfTaskId, null);
    assert.equal(first.attempt, 1);
    assert.equal(first.state, "failed");
    assert.equal(first.reason, "skill_bundle_unavailable");
    assert.equal(first.startedAt, null, "skill resolution precedes launch");
    assert.equal(child.retryOfTaskId, first.taskId, "native retry link");
    assert.notEqual(child.taskId, first.taskId);
    assert.equal(child.attempt, 2);
    assert.equal(child.state, "completed");
    assert.ok(Date.parse(first.completedAt) <= Date.parse(child.startedAt));
    for (const attempt of lineage.attempts) {
      assert.deepEqual(attempt.binding, binding, `${name} attempt ${attempt.attempt} binding`);
      assert.equal(attempt.maxAttempts, 2);
      assert.ok(attempt.deliveryClosed && attempt.cleanupClosed);
      assert.ok(Date.parse(attempt.completedAt) <= observed);
      if (attempt.startedAt)
        assert.ok(Date.parse(attempt.startedAt) <= Date.parse(attempt.completedAt));
    }
    return;
  }
  if (name === "active-lineage") {
    assert.equal(lineage.adoptionConfirmed, true, "active-lineage adoption confirmed");
    assert.equal(lineage.closed, false, "active-lineage never authorizes release");
    assert.equal(lineage.quarantined, false, "active-lineage not quarantined");
    assert.equal(lineage.unresolvedRetryProducer, false, "active-lineage settled producer");
    assert.ok(
      !Object.hasOwn(lineage, "promotionClosed") && !Object.hasOwn(lineage, "followUpClosed"),
      "active-lineage no closure authority",
    );
    assert.equal(lineage.attempts.length, 2, "active-lineage complete attempt lineage");
    const [root, active] = lineage.attempts;
    assert.equal(root.taskId, lineage.workerRunId, "active-lineage worker root");
    assert.equal(root.retryOfTaskId, null);
    assert.equal(root.attempt, 1);
    assert.equal(root.state, "failed");
    assert.equal(root.reason, "skill_bundle_unavailable");
    assert.equal(root.startedAt, null, "skill resolution precedes launch");
    assert.equal(active.taskId, lineage.activeTaskId, "active-lineage active task");
    assert.equal(active.state, lineage.activeState, "active-lineage active state");
    assert.equal(active.attempt, 2);
    assert.equal(active.retryOfTaskId, root.taskId, "active-lineage native retry link");
    assert.ok(
      active.startedAt && Date.parse(active.startedAt) <= observed,
      "active-lineage active timing",
    );
    assert.ok(
      Date.parse(active.startedAt) >= Date.parse(root.completedAt),
      "active-lineage attempt progression",
    );
    assert.ok(
      !Object.hasOwn(active, "completedAt") &&
        !Object.hasOwn(active, "deliveryClosed") &&
        !Object.hasOwn(active, "cleanupClosed"),
      "active attempt has no closure assertions",
    );
    const activeStates = new Set(
      documents.get("observer-projection.schema.json").$defs.activeAttempt.properties.state.enum,
    );
    assert.equal(
      lineage.attempts.filter((attempt) => activeStates.has(attempt.state)).length,
      1,
      "active-lineage one active attempt",
    );
    for (const attempt of lineage.attempts) {
      assert.deepEqual(attempt.binding, binding, `${name} attempt ${attempt.attempt} binding`);
      assert.equal(attempt.maxAttempts, 2);
    }
    return;
  }
  assert.fail(`unhandled lineage fixture ${name}`);
}

checkRules();
checkManifest();
checkApi();
checkAuthority();
checkManagedSend();
checkResults();
checkObserverSchema();
for (const name of ["free", "at-cap"]) checkObserver(name, "admission");
for (const name of ["closed-lineage", "active-lineage", "quarantined-late-retry"])
  checkObserver(name, "lineage");
assert.deepEqual(used, new Set(examples.keys()), "every example must have a validation case");
console.log(
  `Validated ${operations.length} hooks, ${documents.size} schemas, ${examples.size} fixtures, Ed25519 proofs, hook HMAC, helper-only consume and observer privacy invariants and v1 additive compatibility.`,
);
