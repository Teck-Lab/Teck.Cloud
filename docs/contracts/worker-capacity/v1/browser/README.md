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
runtime, agent, retry family or issue. Use the shared [K1 signing and launch
profile](https://github.com/Teck-Lab/Teck.Cloud/blob/38a0ca7908ef273d59d606ad8745da07459c4cda/docs/contracts/worker-capacity/v1/README.md)
with the browser-specific audience and operations below. A Multica v0.16.1
agent hook signs the agent ID, not the originating run or issue. It cannot
replace a task proof.

### Signed member POSTs

The panel calls the host bridge with issue context, never the broker from an
iframe. The **server** delivers the invocation by HTTPS POST to the exact
consented private destination. No redirect, query or GET projection. A fixed
manifest destination per hook can terminate at the broker's trusted ingress:
verify the original bytes once, then route internally using the verified
`input.sessionId` for the session path below. Do not require Multica to
interpolate a path, sign a rewritten body or send a second invocation.

1. Require `application/json`, at most 1 MiB of raw body before parsing, and
   exactly one each of `User-Agent: Multica-Hooks/1`, `X-Multica-Timestamp`
   (Unix seconds), `X-Multica-Signature: v1=<64 lowercase hex>` and
   `X-Multica-Plugin-Installation` (UUID). Pin the host and provision its
   installation key. The host derives it with HMAC-SHA256 keyed by the **32
   decoded raw bytes** of `MULTICA_PLUGIN_SECRET_KEY` over UTF-8
   `multica-plugin-hook-signature:v1:<installation UUID>`. The receiver uses
   only the decoded installation `whsec_<hex>` value, never the deployment key.
   Verify HMAC-SHA256 with that key over ASCII timestamp, a literal dot and the
   **exact raw body bytes**, comparing in constant time. Allow at most +/- five
   minutes of skew. Atomically reject exact replays with a durable fingerprint
   across replicas and restarts through the full acceptance window, including
   future skew. Invocation and delivery IDs are provenance, not business keys.
2. Authenticate the POST and validate the closed top-level
   `SignedMemberInvocation` envelope in [OpenAPI](openapi.yaml): version,
   invocation_id, attempt, occurred_at, hook_key pattern, ui/manual trigger,
   workspace_id, installation_id, actor shape and issue_id, with `input` as an
   object. Reject duplicate keys at any depth, unknown top-level fields, config
   and callback fields with 400 `VALIDATION_FAILED`. Never use config as
   authority or redeem, store or log callbacks. Require the header installation
   to equal signed `installation_id`; resolve it with the pinned host and signed
   `workspace_id` through `ITenantDirectory` as above. Do not apply
   destination-specific input validation yet.
3. After authentication and top-level structural validation, map the signed
   `hook_key` and actor to the destination **before** destination input
   validation: require `hook_key` equal to the route (`browser_inspect` or
   `browser_revoke`) and a signed `member` actor. A wrong hook key or
   non-member actor is an authenticated binding mismatch and gives one generic
   403 `RESOURCE_NOT_VISIBLE` before lookup, even when the payload is a valid
   sibling-hook envelope (for example, a genuine `browser_revoke` envelope
   presented to the inspect route). Only after that hook/actor match, validate
   closed `input` against `SignedBrowserInspectInput` or
   `SignedBrowserRevokeInput` (400 on malformed input), then require signed
   `issue_id == input.issueId` and exact `input.sessionId == {sessionId}`.
   Check even an internally projected path. Authorize the signed member for
   **inspect** or **revoke**, respectively, on that managed issue before any
   protected lookup. Visibility alone is not permission. Map only verified
   `{tenantId, workspaceId, issueId, sessionId, actor: member, invocation provenance}`
   to the internal operation, plus signed `input.reasonCode` for revoke.
   Issue or target mismatch also gives that generic 403 before lookup without
   protected output. Invalid or replayed authentication gives 401. The host
   discards non-2xx bodies; show only a safe failure, never treat it as a
   business result.

### Direct task proof

Reuse K1's private launch broker, not a second issuer. At a trusted daemon
launch, corroborate the approved assignment-triggered leader's exact live
host, installation, workspace, issue, agent, run, runtime, squad, role and
trigger binding. Reject comment-triggered or ambiguous resumed turns. Never
enroll from prompts, self-asserted IDs, tool input or an agent-wide secret.
Issue a browser [enrollment](task-proof.schema.json#/$defs/enrollment) with
K1's identical fields and an explicit browser `allowedOperations` subset;
lease-only enrollment grants no browser access. The caller is the enrolled
leader `agentId` + `runId`, **not** the worker target `workerAgentId` +
`runtimeId`. Only the task-isolated helper holds the ephemeral Ed25519 private
key. Bind its 32 raw public key bytes as unpadded base64url in that private
record, never as caller input.

Over the direct authenticated TLS channel, send `Authorization: Bearer` with
unpadded base64url of the UTF-8 [proof JSON](task-proof.schema.json). Pin
`version: 1`, audience `worker-capacity-browser-v1` and the route's
`x-task-operation`: `browser_create`, `browser_inspect`, `browser_grant` or
`browser_release`. K1's `worker-capacity-hook-v1` is only for the five lease
hooks. Neither audience nor operation is interchangeable.

`argumentsDigest` is `sha256:` plus lowercase hex SHA-256 of UTF-8 RFC 8785
JCS of the entire closed operation arguments object **excluding proof**. For
create use the body as supplied (before effective defaults); on session routes
add the path `sessionId` as a top-level field alongside every body field.
For example, task inspect signs `{issueId, sessionId}`. Sign the UTF-8 K1
transcript with Ed25519: literal first line, then exact wire values in this
order, one LF between lines, **no trailing LF**:

```text
worker-capacity-proof-v1
audience
operation
enrollmentId
installationId
workspaceId
issueId
agentId
runId
keyId
nonce
issuedAt
expiresAt
argumentsDigest
```

Require a fresh nonce of at least 128 cryptographically random bits in lowercase
hex, 64 signature bytes in unpadded base64url, UTC `Z`,
`issuedAt <= now < expiresAt` and a positive lifetime at most 120 seconds
covered by enrollment.
Verify the audience, operation, digest, signature and complete tuple against
the pinned host, trusted active unrevoked enrollment, live binding, allowed
operation and input issue. Atomically consume the single-use enrollment nonce
durably across replicas and restarts **before lookup**. Proof failure is generic
non-2xx, never `not_found`. No signing material, proof or reusable grant in
prompts, model context, MCP configuration, tool output, URLs or logs.

### Scoped access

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

Relative to `/v1/worker-capacity/browser/sessions`. Require POST with
`application/json` (at most 1 MiB raw), `issueId` in the helper body or signed
member `input`, and no query. Reject unknown or duplicate inputs,
including extra query parameters and nested fields. No `tenantId`, `workspaceId`,
`runId`, `agentId`, `providerId`, vendor URL, credential, cookie or profile ID
is client input. The panel cannot create, grant, release or claim.

| Method and suffix                | Authority                                 | Success                                  | Possible HTTP 200 problem codes                                                                                                           |
| -------------------------------- | ----------------------------------------- | ---------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------- |
| POST collection                  | Task                                      | Reserve or read back same create intent  | `intent_conflict`, `session_already_active`, `cleanup_pending`, `budget_denied`, `policy_denied`, `network_denied`, `provider_ineligible` |
| POST `/{sessionId}/inspect`      | Signed member with inspect permission     | Redacted snapshot only                   | `not_found`                                                                                                                               |
| POST `/{sessionId}/task-inspect` | Task                                      | Redacted snapshot only                   | `not_found`                                                                                                                               |
| POST `/{sessionId}/grant`        | Task                                      | Rotate and deliver one gateway grant     | `not_found`, `not_ready`, `stale_revision`, `budget_denied`, `policy_denied`, `network_denied`                                            |
| POST `/{sessionId}/release`      | Task                                      | Graceful stop or current state           | `not_found`, `stale_revision`                                                                                                             |
| POST `/{sessionId}/revoke`       | Signed issue actor with revoke permission | Immediate invalidation and current state | `not_found`                                                                                                                               |

A successful result has `version: 1`, `outcome: ok` and `session`; only grant
success adds `grant`. Success reports current state, not necessarily readiness
or cleanup. A business refusal contains only `version`, `outcome: problem` and
`code`. Validate against the operation's result schema, not just the shared
`BusinessProblem`. Every non-grant success forbids `grant` at the response
root and reserves the property name `grant` at every depth of session and
extension data (even null), while preserving unrelated additive fields; no
extension may carry secret material or confer authority.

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
5. **Immediately before any provider contact for allocation**, including delayed, recovered
   and fallback dispatch, synchronously fence the send against the current
   session and revision. Require fresh live exact run and enrollment authority
   (at most five seconds old), separately fresh active tenant, approved route,
   policy and origin, matching held reservation and slot, `now < expiresAt`,
   and no stop, revoke or blocking hold. Admission alone is insufficient. Any
   failed or unavailable check means **no provider call** and no fallback. For
   a delayed first dispatch proven never sent, record zero allocation attempts,
   `unallocated` with `allocationFailed` or the first pre-dispatch stop cause,
   `releasedUnallocated` and free the slot. Never infer no earlier contact from
   a failed fence; retain uncertain holds for scoped reconciliation and cleanup.

Only consider fallback sequentially, before allocation: the previous candidate
must be definitively unavailable/ineligible before dispatch or prove no
allocation. Keep the same slot and original deadline; re-evaluate and reserve
for the next candidate before contact. Require identical scope, authority,
network mode and origin, egress, region, downloads, capabilities and policy.
Never race, relax controls, route around a denial, fall back after allocation,
or try another candidate after an uncertain attempt. A timeout, lost create
acknowledgement or ambiguous provider error means `unknown`, not failure.
Proof of no browser allocation is not proof of no charge. **v1 is restricted to
zero-vendor-spend local Chromium**; every metered or paid provider remains
ineligible for v1 regardless of allowance, so no metered attempt can occur
under this contract. V1 wire schemas enforce `providerId` null or
`local-chromium` and `maxSpendMinor: 0`; a remote-provider or positive-spend
session or grant fails validation. A future major version that admits a
metered provider must first define an explicit stop state for confirmed
non-allocation with unresolved billing and retain its hold; v1 never frees a
reservation or reuses budget without settlement or proven no liability.

### State and settlement

Use the authoritative broker clock and RFC 3339 UTC `Z` instants. Set
`createdAt < expiresAt <= createdAt + requested duration`, further clamped by
policy and provider limits. Never extend expiry on retry or reconnect. Persist
monotonic, positive decimal-string revisions starting at `1`; compare as
arbitrary-precision integers and use atomic compare-and-set. A browser
`revision` is never a K1 lease `generation` (positive safe integer); never
compare, convert or equate them. IDs are opaque.
`updatedAt` tracks the snapshot; `stoppedAt` is null until terminal settlement.

| State         | Allocation          | Cleanup                                  | Reservation           | Slot / grants                   |
| ------------- | ------------------- | ---------------------------------------- | --------------------- | ------------------------------- |
| `reserved`    | `none`              | `notRequired`                            | `reserved`            | Held; none                      |
| `allocating`  | `none` or `unknown` | `notRequired` or `pending`, respectively | `committed`           | Held; none                      |
| `active`      | `allocated`         | `notRequired`                            | `committed`           | Held; grant only while eligible |
| `stopping`    | `unknown`           | `pending` or `unknown`                   | `settling`            | Held; all invalid               |
| `stopping`    | `allocated`         | `pending`, `unknown` or `confirmed`      | `settling`            | Held; all invalid               |
| `closed`      | `allocated`         | `confirmed`                              | `settled`             | Released; terminal              |
| `unallocated` | `none`              | `notRequired`                            | `releasedUnallocated` | Released; terminal              |

Advance `reserved` to `allocating`, then to `active` only on confirmed isolated
allocation while still eligible. Resolve uncertainty idempotently using the
stable operation and internal provider session ID, authoritative lookup or
local process supervision where available. If stopped, clean up a late success;
never reactivate it. An in-flight stop with uncertain allocation enters
`stopping` with `unknown`, not `unallocated`. Keep the reservation and slot
until authoritative cleanup **and** billing settlement at or below
`maxSpendMinor` (`closed`), or definitive proof of no allocation (`unallocated`,
including pre-dispatch revoke/expiry or definitive failure without fallback,
recorded as `allocationFailed` when no earlier cause applies). Confirmed cleanup
with unsettled billing is still `stopping`: keep the slot and reservation,
first stop cause and null `stoppedAt`. Unknown allocation cannot have confirmed
cleanup. Only confirmed cleanup **and** settled billing permit `closed`.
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

At admission, issuance and **every upgrade**, and at least every five seconds
whenever a browser process or any egress route (`publicWeb` or
`privateDevOrigin`) exists—whether or not a CDP client is attached or
forwarding—revalidate the exact live run and active enrollment with the
authoritative observer and launch broker. The periodic check is broker-owned
and never suspended by CDP disconnect, grant expiry or inactivity. Bound
evidence age to five seconds absolute from source-request start, or less if
authority expires sooner. Never keep any browser egress or existing flow alive
past that bound while waiting for refresh. Tenant freshness is a separate
five-second check and cannot establish run authority; a fresh tenant never
substitutes for exact-run authority. A grant's TTL alone never authorizes
forwarding or keeps an egress route alive. On a changed or terminal run,
revocation, expiry or inability to freshly establish authority, synchronously
invalidate grants, refuse upgrades, stop forwarding, close existing streams,
block all browser egress for both `publicWeb` and `privateDevOrigin`, withdraw
the private egress route where present, close or block existing flows and enter
the stop fence below, retaining holds. At the same bounded interval (at least
every five seconds, independent of CDP attachment) revalidate current route,
policy and origin approval whenever any browser process or egress route exists,
including idle periods with no active flow; separately, before admitting any
new flow or connection on an existing route (including an idle private route)
require fresh approval evidence no more than five seconds old. Expired,
withdrawn, changed or unverifiable approval fails closed **before** admitting a
new flow, blocks all egress, closes existing flows and triggers the same stop
fence even when run and enrollment remain valid, without waiting for a new
grant. Record `terminalRun` for a terminal run or `policyViolation` for lost
authority or route approval unless another cause already won.

Release checks `expectedRevision` for a new stop and persists `reasonCode`
unchanged: `taskCompleted`, `taskReleased`, `taskFailed` or `taskCancelled`.
A repeated in-scope release while stopping or terminal returns current state
even with an old revision, without rewriting the cause or duplicating cleanup.
Revoke takes `operatorRevoked`, `policyViolation` or `budgetExceeded`, **never**
a revision. Always invalidate synchronously for an authorized in-scope revoke,
even if already stopping or closed.

**Stop fence.** Before and independently of browser process cleanup, every stop
must synchronously invalidate grants, close CDP streams, block all browser
traffic for both `publicWeb` and `privateDevOrigin`, withdraw the task's
private egress route where present and close or block existing browser flows.
Cutting CDP alone does not stop browser traffic, and a disconnected CDP client
never pauses authority revalidation or keeps either egress mode live. Never
restore any route while stopping, terminal or cleanup is unknown. If blocking,
withdrawal or flow closure cannot be confirmed, fail closed, retain holds and
do not report stop completion.

Trigger the fence at hard expiry (`expiry`), on an authoritative terminal run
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

Use draft 2020-12 with format checks. Validate each `kind` wrapper's `body`
against its OpenAPI schema (capitalize the first letter), including `$ref`
siblings. These synthetic examples prove neither runtime behavior nor authority.

- Six request bodies: [create](example-request-create-private-dev.json),
  [direct inspect](example-request-task-inspect.json), [grant](example-request-grant.json),
  [release](example-request-release.json), [signed inspect](example-request-inspect.json)
  and [signed revoke](example-request-revoke.json). The latter two are envelope
  bodies, not replayable deliveries. With valid fresh authentication, match
  `issue_id` to `input.issueId` and `input.sessionId` to path `bsess_demo_01`;
  change only the path to `bsess_demo_02`, mismatch the signed issue, use a
  non-member actor or send the actual signed revoke envelope to the inspect
  route and expect one generic 403 before lookup (hook/actor mapping runs before
  destination input validation). A request that matches hook/actor but has a
  malformed destination input, wrong trigger, extra fields or query fails
  structural/input validation with 400.
  [Forbidden create](example-forbidden-create-request.json)
  must fail `CreateBrowserSessionRequest`.
- Eleven operation-specific result bodies: create [active](example-session-active.json),
  [allocation unknown](example-session-allocating-unknown.json),
  [unallocated](example-session-unallocated.json) and [failed](example-session-unallocated-failure.json);
  [inspect](example-session-inspect-redacted.json); [grant](example-session-grant.json);
  revoke [with private cleanup unknown](example-session-revoked-unknown-cleanup.json)
  and [publicWeb cleanup unknown](example-session-public-web-cleanup-unknown.json);
  release [cancelled](example-session-release-stopping-task-cancelled.json),
  [cleanup confirmed but unsettled](example-session-stopping-cleanup-confirmed-unsettled.json)
  and [expiry settled](example-session-expired-closed.json). Revoke and release
  are alternative histories. Both stop results require blocking `publicWeb`
  and `privateDevOrigin` traffic with unknown cleanup still holding the slot
  and reservation. For release repeat with revision `4`, reason `taskReleased`
  and fresh proof: the first cause stays `taskCancelled` and total cleanup
  dispatches stay one. Reject confirmed cleanup on unknown allocation or
  `closed` with unsettled billing. The active snapshot must **fail**
  `ReleaseBrowserSessionResult` and `RevokeBrowserSessionResult`; accepted stop
  successes exclude known pre-stop states while preserving additive
  properties. The grant body must pass `GrantBrowserSessionResult` and
  **fail all four non-grant result schemas**. Unrelated additive success
  fields remain valid. The [forbidden remote-provider grant](example-forbidden-grant-remote-provider.json)
  must **fail** `GrantBrowserSessionResult` (remote provider and positive
  vendor spend are ineligible in v1); a local-Chromium snapshot with positive
  `maxSpendMinor` must also fail. The [forbidden nested grant snapshot](example-forbidden-nested-grant-snapshot.json)
  must **fail** every non-grant result schema and every nested `grant` key
  (including inside additive extension objects and arrays) is rejected.
  Unrelated nested additive fields remain valid.
- Validate each [problem catalog](example-problems.json) entry as `Problem`.
  Validate all 44 [decisions](example-decisions.json) together against the
  [policy schema](browser-policy.schema.json). Check scenario IDs, conditions,
  signed hook-key/actor/issue/target mapping facts and reasons, including the
  wrong-actor, actual-revoke-envelope-on-inspect-route 403 cases,
  disconnected-CDP private-egress authority-loss case, private-route approval
  withdrawal and idle-route stale-approval cases, publicWeb cleanup unknown case
  and explicit all-egress-blocked/new-flow-blocked stop facts. For each HTTP case, resolve `responseFixture`
  or use `response` and validate against the **operation and status** in OpenAPI.
  Reject cross-operation fixtures and codes, bridge grant delivery, missing
  stop-fence facts (including separate `allEgressBlocked` evidence), route
  approval loss, or released holds before settlement. Check identity, revision,
  clock order, grant bounds, redaction and recorded state against each snapshot.
  `allocationAttempts` counts dispatches for the intent including retries.
  `fallback`, `dispatch` and `stream` are broker decisions, not HTTP operations;
  their facts are neither client input nor response data.
