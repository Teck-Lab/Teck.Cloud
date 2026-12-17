# Per-task browser broker contract v1

[OpenAPI 3.1](openapi.yaml) defines the JSON wire format. This page defines the
required authorization, ordering and isolation rules. Multica owns runs; the
Teck.Cloud broker owns browser sessions, reservations and connection grants.
One task can hold **one live or unresolved session**, not one per provider,
intent or invocation. No other turn of the same agent inherits it.

This is a contract, not an available service, provider integration, deployment or
live CDP proof. It authorizes no account, purchase, call, public relay or access
to user tabs. The [provider decision table](providers.md) covers Cloudflare
Browser Run, Browserbase, Kernel, Browserless and local Chromium. Remote options
are blocked at kickoff. Only isolated, broker-launched local Chromium can be
considered for an approved private development route.

## Authority before lookup

Bind the configured host, installation and workspace to one active immutable
Keycloak organization UUID through `ITenantDirectory` and the existing
[tenant boundary](../../../../identity-tenancy.md). Active status has five
seconds absolute freshness from source-request start, no stale fallback, and
does not establish membership or action permission. No parallel tenant resolver,
default tenant, tenant header, prompt or client-selected authority is valid.

The exact task is `(tenantId, workspaceId, issueId, runId, agentId)`. The last
four are trusted Multica identifiers; `runId` is the exact task/run, not a
runtime, agent, retry family or issue. Use the K1 lease/handoff scope and
signed-delivery/launch-broker model. K1's wire contract is not present at this
revision. Reconcile signing, enrollment, canonical arguments and scope with K1
before integration; do not introduce a second identity model.

- **Task proof.** A verified v0.16.1 agent hook signs an agent ID, not a run or
  issue. At trusted launch, corroborate daemon launch identity and live host
  binding (including any required squad/role). Enroll only the approved run and
  bind an ephemeral signing key to its isolated helper. Never enroll from tool
  input, self-asserted IDs or an agent-wide secret. For each invocation require
  a fresh short-lived bearer proof for `worker-capacity-browser`, signed over
  the exact binding, installation, authorized operation, target, canonical
  arguments, lifetime and single-use nonce. Verify issuer, signature, audience,
  time, nonce and still-active enrollment before lookup; match the signed agent
  at hook ingress. At admission and every grant, freshly corroborate the exact
  live run, issue, workspace and agent with the authoritative host observer.
  Neither the browser nor the prompt receives the signing key.
- **Host signed.** The panel uses the trusted host bridge, never a direct
  credentialed iframe call. At ingress size-bound the original signed delivery,
  verify `X-Multica-Signature` (v1 HMAC over `X-Multica-Timestamp`, a literal
  dot and the unmodified raw body) in constant time, allow at most five minutes
  of skew and durably reject exact replays across replicas and restarts. Apply
  the same delivery checks to agent hooks. Verify the signed installation,
  workspace, actor, issue, operation, session target and arguments against the
  projected HTTP request. This includes a **fresh signed invocation for GET**:
  the URL, query or a signature over an empty body cannot supply this context.
  If the original authenticated binding cannot be verified, fail closed. Never
  reuse a delivery for a different path, selector or action.

Every operation requires `issueId` (UUID), a selector that must match the
trusted issue. Authorize the actor for this action on this issue **before**
lookup. Resolve the host-visible run binding inside that authorized issue;
task access requires the exact enrolled run and agent. Constrain session reads
and mutations by tenant, workspace, issue, authorized run binding and session,
never a bare session ID. An absent session or a foreign session under an
otherwise authorized issue (including another tenant, issue or task) yields
exactly HTTP 200 `{"version":1,"outcome":"problem","code":"not_found"}`.
Do not disclose existence, state or revision. An unauthorized issue, tenant or
action, or authenticated agent-only identity, yields generic 403 instead.

## Operations

Relative to `/v1/worker-capacity/browser/sessions`. JSON POST bodies include
`issueId`; GET takes it in the query. Reject unknown or duplicate inputs,
including extra query parameters and nested fields. No `tenantId`, `workspaceId`,
`runId`, `agentId`, `providerId`, vendor URL, credential, cookie or profile ID
is client input. The panel cannot create, grant, release or claim.

| Method and suffix              | Authority                                 | Success                                  | Possible HTTP 200 problem codes                                                                                                           |
| ------------------------------ | ----------------------------------------- | ---------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------- |
| POST collection                | Task                                      | Reserve or read back same create intent  | `intent_conflict`, `session_already_active`, `cleanup_pending`, `budget_denied`, `policy_denied`, `network_denied`, `provider_ineligible` |
| GET `/{sessionId}?issueId=...` | Task or signed issue viewer               | Redacted snapshot only                   | `not_found`                                                                                                                               |
| POST `/{sessionId}/grant`      | Task                                      | Rotate and deliver one gateway grant     | `not_found`, `not_ready`, `stale_revision`, `budget_denied`, `policy_denied`, `network_denied`                                            |
| POST `/{sessionId}/release`    | Task                                      | Graceful stop or current state           | `not_found`, `stale_revision`                                                                                                             |
| POST `/{sessionId}/revoke`     | Signed issue actor with revoke permission | Immediate invalidation and current state | `not_found`                                                                                                                               |

A successful result has `version: 1`, `outcome: ok` and `session`; only grant
success adds `grant`. Success reports current state, not necessarily readiness
or cleanup. A business refusal contains only `version`, `outcome: problem` and
`code`. Use `x-business-problems` on each operation to narrow the shared union.

### Admission, retry and spend

Create requires a UUID `intentId` and `requirements.maxDurationSeconds` (integer
1 through 3600). Normalize omitted network to `{mode: publicWeb}`, downloads to
`deny` and capabilities to `[cdp]`; an explicit capabilities array must be
nonempty, unique and CDP-only. Compare the canonical effective request (including
defaults, not JSON property order or proof metadata) under the exact task and
create intent. Serialize admission against both the intent and task slot:

1. Same intent, changed arguments: `intent_conflict`. Same intent and arguments:
   return that session's current state even after a lost response, ambiguous
   allocation or closure. Never start a second allocation for a retry.
2. A new intent with unknown prior allocation or cleanup gets `cleanup_pending`.
   Otherwise an occupied slot, including ordinary stopping, gives
   `session_already_active`. Do not change intent to escape a hold.
3. Evaluate the server allowlist, requirements and effective policies without
   provider calls. Compute worst-case spend in integer minor units and duration
   from verified rates, units, rounding, add-ons and available quota. Check
   tenant-period, workspace, task, concurrency and provider limits atomically.
   Missing or uncertain prices, units or quota, disabled budgets, unbounded
   exposure or insufficient caps mean `budget_denied` before selection or
   contact. Kickoff paid allowance is **zero**: all paid options are denied,
   even with advertised credits. Local Chromium has zero vendor spend
   (`maxSpendMinor: 0`) but still needs a bounded reservation and slot.
4. Persist the unique session, slot, intent binding and maximum budget/duration
   as `reserved` **before any provider call**. Durably commit the reservation
   and record the selected candidate and allocation operation before dispatch.
   Protect dispatch against concurrent stops and duplicate delivery. An attempt
   that may have escaped is not proof of no allocation, including after a crash.

Only consider fallback sequentially, before allocation: the previous candidate
must be definitively unavailable/ineligible before dispatch or prove no
allocation. Keep the same slot and original deadline; re-evaluate and reserve
for the next candidate before contact. Require identical scope, authority,
network mode and origin, egress, region, downloads, capabilities and policy.
Never race, relax controls, route around a denial, fall back after allocation,
or try another candidate after an uncertain attempt. A timeout, lost create
acknowledgement or ambiguous provider error means `unknown`, not failure.

### State and settlement

Use the authoritative broker clock and RFC 3339 UTC `Z` instants. Set
`createdAt < expiresAt <= createdAt + requested duration`, further clamped by
policy and provider limits. Never extend expiry on retry or reconnect. Persist
monotonic, positive decimal-string revisions starting at `1`; compare as
arbitrary-precision integers and use atomic compare-and-set. IDs are opaque.
`updatedAt` tracks the snapshot; `stoppedAt` is null until terminal settlement.

| State         | Allocation               | Cleanup                                  | Reservation           | Slot / grants                   |
| ------------- | ------------------------ | ---------------------------------------- | --------------------- | ------------------------------- |
| `reserved`    | `none`                   | `notRequired`                            | `reserved`            | Held; none                      |
| `allocating`  | `none` or `unknown`      | `notRequired` or `pending`, respectively | `committed`           | Held; none                      |
| `active`      | `allocated`              | `notRequired`                            | `committed`           | Held; grant only while eligible |
| `stopping`    | `allocated` or `unknown` | `pending` or `unknown`                   | `settling`            | Held; all invalid               |
| `closed`      | `allocated`              | `confirmed`                              | `settled`             | Released; terminal              |
| `unallocated` | `none`                   | `notRequired`                            | `releasedUnallocated` | Released; terminal              |

Advance `reserved` to `allocating`, then to `active` only on confirmed isolated
allocation while still eligible. Resolve uncertainty idempotently using the
stable operation and internal provider session ID, authoritative lookup or
local process supervision where available. If stopped, clean up a late success;
never reactivate it. An in-flight stop with uncertain allocation enters
`stopping` with `unknown`, not `unallocated`. Keep the reservation and slot
until authoritative cleanup **and** billing settlement at or below
`maxSpendMinor` (`closed`), or definitive proof of no allocation (`unallocated`,
including pre-dispatch revoke/expiry or definitive failure without fallback,
recorded as `allocationFailed`).
No timeout, elapsed deadline, disconnect, operator assertion or mere closing
acknowledgement releases a hold. If reconciliation is unavailable or inconclusive,
retain the hold. Revalidate tenant and scope for durable reconciliation; quarantine
disabled-tenant holds for authorized resolution.

### Grants and stops

Grant requires a fresh invocation with a UUID grant `intentId` and
`expectedRevision`. After scope checks, inactive, uncertain, stopping or expired
sessions give `not_ready` even on stale reads. Otherwise require matching
revision, live corroboration, held budget and slot, current network/download
permission and no stop. Serialize issuance with stops. Advance the revision and
atomically replace the single active grant, immediately fencing the prior one.
Never replay a secret; after a lost response inspect and rotate with a new
intent and current revision.

Grant is **helper-direct only**. Do not expose it as a Multica hook, agent tool,
MCP adapter action or panel action: the v0.16.1 agent MCP adapter returns
successful JSON as tool-result text, which would expose the bearer secret.
The task-isolated helper calls the broker directly over its authenticated TLS
channel with its task proof. A grant request arriving through the hook/MCP
bridge, or without the verified helper-direct channel, receives generic 403
`RESOURCE_NOT_VISIBLE` and no secret. If the private helper-direct delivery path
cannot be established, grant issuance fails closed with 503
`SERVICE_UNAVAILABLE` and no token is issued. Every authenticated broker
response carries `Cache-Control: no-store`; gateways and shared caches bypass
these routes and must never serve a cached create, inspect, grant, release or
revoke response without reaching current broker authentication and replay
checks.

The task-isolated helper receives a `no-store` response with opaque `grantId`,
`protocol: cdp`, audience `worker-capacity-browser-gateway`, a bearer `token`
and `wss://api.teck.cloud/v1/worker-capacity/browser/gateway/{sessionId}` for
that session only. Generate `token` from at least 128 bits of cryptographically
secure randomness (at least 22 base64url characters after `bsg_`), store only a
hash, compare in constant time and never log or return it again. The committed
placeholder token is fictional. Require
`0 < expiresAt - issuedAt <= 300 seconds` for the grant and cap it at session
expiry. Authenticate via the protected upgrade's Authorization bearer header,
never a URL or query. Validate the current grant, session, task binding,
audience and deadlines; fail closed if validity cannot be established. At
rotation, grant expiry or invalidation, reject new connections **and stop
forwarding on existing connections synchronously**, closing those streams.
Grant expiry alone does not extend or release the session.

Release checks `expectedRevision` for a new stop and persists `reasonCode`
unchanged: `taskCompleted`, `taskReleased`, `taskFailed` or `taskCancelled`.
A repeated in-scope release while stopping or terminal returns current state
even with an old revision, without rewriting the cause or duplicating cleanup.
Revoke takes `operatorRevoked`, `policyViolation` or `budgetExceeded`, **never**
a revision. Always invalidate synchronously for an authorized in-scope revoke,
even if already stopping or closed.

All stops invalidate before and independently of cleanup. Trigger also at or
after hard expiry (`expiry`), on an authoritative terminal/closed run
(`terminalRun`), server policy or budget violation, or `providerTerminated`.
Record the first cause, move to `stopping` and request cleanup, or finalize
when already proven safe. A definitive pre-allocation failure with no fallback
and proven no allocation records `allocationFailed` and finalizes `unallocated`.
A browser stop never cancels a Multica run or stops or restarts a runtime.

## Isolation and redaction

- Use a fresh isolated context/profile for every session. Never import, share
  or reuse cookies, profiles, tabs or debugging endpoints. Local Chromium runs
  in an isolated private fixture with loopback-only CDP and a fresh non-default
  user data directory (Chrome 136). Gateway only; no public relay or attachment
  to a user's browser.
- The gateway is **not a transparent CDP pass-through**. Terminate the task's
  CDP connection at the broker and mediate an allowlisted command/event/media
  surface. Deny unknown commands and filter or reject results that expose
  upstream provider control, live-view or debug URLs, vendor session IDs or
  credentials, broker paths or secrets, or anything that can bypass network or
  download policy. In particular deny provider CDP extension/live-URL calls,
  `file:`/`chrome:`/`devtools:`/`chrome-extension:` navigation or reads,
  host-file and arbitrary download controls, profile/context escapes and
  proxy/interception or egress changes. Never forward a raw upstream response
  that contains a provider control URL; return a safe stable error instead.
- A fresh browser profile is not filesystem isolation. Run each browser process
  in a task-confined sandbox with no broker host credentials, configuration,
  secrets, control sockets, proxy configuration or other tenants' data
  readable or mounted. Give it only its ephemeral profile and, when allowed,
  the bounded task download volume; keep the rest read-only and enforce
  process, memory, disk and lifetime limits. Operator cleanup must terminate
  the confined process and remove the profile.
- Enforce egress outside untrusted browser control. `publicWeb` permits no
  private destinations. Deny loopback, link-local, metadata (`169.254.169.254`,
  `fd00:ec2::254`), RFC1918 and other private IPv4/IPv6 ranges, internal
  services, control planes, broker credentials and other tenants' networks.
  Apply to resolutions, actual peers, redirects, subresources and sockets;
  prevent DNS rebinding and CDP or proxy bypass. Deny on uncertainty.
- The sole private exception is `privateDevOrigin` on `local-chromium`: resolve
  an opaque `originRef` in the verified tenant and workspace, explicitly
  authorize that task for one exact development origin and allow only that
  route through broker-controlled egress. Never grant a subnet or access to
  metadata, loopback or control services. No raw host, IP or URL input. Unknown,
  foreign or unsafe references and cloud access to private routes are
  `network_denied`. No public-provider tunnel into the fixture.
- Downloads default to `deny`. Permit `allowToTaskSandbox` only by explicit
  policy with bounded size, count and lifetime in that task's isolated sandbox,
  never the broker host, profile or another task's mount. Deny unsupported
  controls. The session reports the effective policy.
- Return only safe public provider IDs, stable codes and safe metadata.
  Diagnostics contain only code, severity and occurrence time. Exclude vendor
  keys, session IDs and connect/CDP URLs, signed live/debug links, cookies,
  profiles, browser contents, raw exceptions, bodies, callback URLs, queries,
  proofs and secrets from snapshots, diagnostics, panels, logs, audit and
  telemetry. The only secret response is the one-time grant to the exact
  helper; never forward it into prompts, shared configuration or tool output.

## Errors and compatibility

| HTTP / code                                                                   | Action                                                                                                                                                             |
| ----------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| 400 `VALIDATION_FAILED`                                                       | Fix malformed or forbidden inputs; never echo them.                                                                                                                |
| 401 `UNAUTHENTICATED`                                                         | Missing, invalid, expired, wrong-audience or replayed proof/signature. Obtain fresh authentication.                                                                |
| 403 `RESOURCE_NOT_VISIBLE`                                                    | No valid scope or action authority. Stop; no protected output.                                                                                                     |
| 503 `SERVICE_UNAVAILABLE`                                                     | Required store, directory or observer unavailable. No admission or grant. Retry safe operations with fresh authentication, bounded exponential backoff and jitter. |
| 200 `not_found`                                                               | Treat as absent; do not probe other scopes.                                                                                                                        |
| 200 `stale_revision`, `not_ready`                                             | Inspect before a new action. Never grant on an old or inactive snapshot.                                                                                           |
| 200 `intent_conflict`, `session_already_active`, `cleanup_pending`            | Correct intent or await authoritative resolution; no second allocation.                                                                                            |
| 200 `budget_denied`, `policy_denied`, `network_denied`, `provider_ineligible` | Budget, policy, route or eligible capability/limit missing. Stop until authorized conditions change.                                                               |

Non-2xx errors use `application/problem+json`; branch on status and stable code,
not title. Do not retry unknown outcomes blindly. Requests and typed business
problem results (including the exact `not_found` field set) are closed. Success
response schemas are open for additive response properties: v1 producers emit
only documented fields and fixture/redaction checks enforce that strict field
set, while consumers ignore additive properties and safely render unknown
extensible states without inferring permissions or transitions. Breaking shape,
meaning, authority or status changes require a new major version.

## Executable fixtures

Validate each `kind` wrapper's `body` against the corresponding OpenAPI schema
(upper-case the first letter), except as noted. These are synthetic data, not
runtime evidence or authorization to spend.

- [Create](example-request-create-private-dev.json), [grant](example-request-grant.json),
  [release](example-request-release.json) and [revoke](example-request-revoke.json).
  The [forbidden create](example-forbidden-create-request.json) must **fail**
  `CreateBrowserSessionRequest`; its prohibited fields are fictional.
- [Active](example-session-active.json), [grant issued](example-session-grant.json),
  [issue inspection](example-session-inspect-redacted.json), [ambiguous creation](example-session-allocating-unknown.json),
  [revoked with uncertain cleanup](example-session-revoked-unknown-cleanup.json),
  [expiry settled](example-session-expired-closed.json),
  [no allocation](example-session-unallocated.json) and
  [definitive allocation failure](example-session-unallocated-failure.json).
- [Problem catalog](example-problems.json): validate each `examples` entry as
  `Problem`. Validate the entire [decision collection](example-decisions.json)
  with the [draft 2020-12 policy schema](browser-policy.schema.json). Check
  scenario IDs, conditions and reasons against the rules above. Resolve each
  success `responseFixture` to its wire body; validate each denial `response`
  directly. Other fields are test facts, never client input or response data.
  `allocationAttempts` counts dispatches for the intent including retries;
  fallback records the decision before next dispatch, not an HTTP operation.
  Check session identity, revision and clock ordering, grant bounds, redaction,
  state combinations and retained holds in addition to structural validation.
  Decision cases bind each fixture to its operation and actor, require
  `helperDirect` on successful grant, and cover the bridge `403` and
  helper-direct-unavailable `503` grant refusals without any token.
