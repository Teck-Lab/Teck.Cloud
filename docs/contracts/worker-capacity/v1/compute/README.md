# Worker capacity compute adapter and spending contract v1

This internal Teck.Cloud service-to-adapter contract defines eligibility, cost admission,
and ownership through cleanup and settlement. [OpenAPI](openapi.yaml) is the normative
wire definition; the [decision schema](decision.schema.json) and executable examples
specify the decision and lifecycle rules. See [A3 in the reviewed design](../../../../../openspec/changes/provision-agent-capacity/design.md#downstream-contracts).

This is contract-only and a review draft until independent review and acceptance of the
exact revision. It adds no Host handlers, gateway routes, persistence, provider SDKs,
credentials, subscriptions, allocations, vendor API calls, live CDP proof, or paid
resources. Contract review is not live provider qualification and authorizes neither
production activation nor a purchased trial. K1 terminology is aligned with the reviewed
plan; compatibility with the unpublished K1 contract is not yet verified.

## Authority and scope

| Authority                                            | Owns                                                                                                                             | Does not establish                                    |
| ---------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------- | ----------------------------------------------------- |
| Teck.Cloud workload identity and lease authorization | Caller identity, operation permission, and tenant/workspace/issue/lease binding                                                  | Vendor eligibility or cost                            |
| Teck.Cloud server policy and verified provider facts | Allowlisted tenant/workspace, provider, exact repository, branch, region, shape, capabilities, quota, rates, and separate limits | A reservation merely because a quote is allowed       |
| Teck.Cloud durable allocation store and usage ledger | Canonical intent, allocation state, scoped holds, and one-time settlement posting                                                | Final cleanup or final vendor billing on their own    |
| Provider or verified billing authority               | Fresh facts bound to the exact account, operation and resource: allocation, final deletion, and final cost or no charge          | Teck.Cloud policy, scope, or permission to reallocate |

Use mutually authenticated TLS workload identity plus the operation's
`worker-capacity.compute.<operation>` permission. Resolve tenant and workspace on the
server from the authenticated lease context. `issueId`, `leaseId`, `intentId`, and route
IDs are selectors, not grants; bind all reads and writes to the validated scope and exact
issue/lease. Do not query another scope or fall back to a global/default tenant. An
absent or foreign issue, lease, or allocation returns the same scoped `404 not_found`
problem (`code: NOT_FOUND`), with no protected output. A valid scoped quote with the
wrong lease or intent, or an unknown quote in the caller's scope, gives the generic
`QUOTE_MISMATCH` problem; do not resolve whether a quote exists outside that scope.

Selection uses only verified, fresh, scoped facts and a server-side allowlist. Select a
single provider for the canonical intent. Never race providers or automatically fall
back. A failed or unknown allocation never authorizes another allocation call, with
the same or another provider; only proof-gathering and safe cleanup may follow. An
explicitly authorized new intent after authoritative closure must pass admission anew.
Keep credentials and provider exception text server-side. Do not pass credentials,
provider-signed URLs, CDP endpoints, or public ingress grants to agents.

## Quote and allocation admission

All money is unsigned integer micro-USD on the wire as canonical decimal strings
(`1 USD = 1,000,000 cost units`). Use integer arithmetic, never JSON floating point.
Each worst-case line is integer `quantity * rateMicrosPerUnit` after normalizing to a
verified billing unit and rounding worst-case usage conservatively. Include compute,
attached resources and any other chargeable exposure through deletion, including idle
time, storage, and data transfer where applicable. Unbounded or unverified exposure
is not an eligible rate/quota fact. Sum lines as `grossCostUnits`. Only verified known
included coverage for the exact owning account, configuration and remaining quota
reduces billable cost when zero-paid eligibility relies on that quota. Credit is
capped at gross cost; `billableCostUnits = grossCostUnits - includedCostUnits`.
No unknown coverage is credited. Distinct scopes that share an entitlement must not
independently reserve the same remaining quota.

Kickoff has **zero paid allowance** (`paidAllowanceCostUnits: "0"`). Separate server
limits are `perTask.maxDurationMinutes` and `perTask.maxCostUnits`,
`workspace.maxConcurrentLeases` and `workspace.periodCapCostUnits`, and
`tenant.maxConcurrentLeases` and `tenant.periodCapCostUnits`. Use gross, not billable,
for task and period caps, even for included capacity. Count each held lease once in
each applicable scope; evaluate period reserved + period settled + the new gross.
Allocate atomically against both scopes' counters and any shared entitlement. Record
the applicable accounting periods on the hold; time or period rollover does not clear
ownership, concurrency, or unresolved exposure. A scope without enabled budgets denies.

Evaluate all applicable rules, in this order, without short-circuiting. If no verified
rate exists, gross-dependent comparisons are not applicable (do not substitute zero).
Return the exact ordered failing codes; an allow has an empty list, and a denial has
no quote or reservation:

| Order | Code                             | Failure condition                                                                                                         |
| ----- | -------------------------------- | ------------------------------------------------------------------------------------------------------------------------- |
| 1     | `provider_not_qualified`         | Candidate or absent from the supported table                                                                              |
| 2     | `provider_not_allowlisted`       | Provider not allowlisted for this scope                                                                                   |
| 3     | `repository_not_allowlisted`     | Exact `(host, owner, name, repositoryId)` tuple not allowlisted                                                           |
| 4     | `branch_not_allowed`             | No exact ref or explicitly configured prefix matches the canonical ref                                                    |
| 5     | `region_not_allowlisted`         | Region not allowlisted or provider region ineligible                                                                      |
| 6     | `shape_not_allowlisted`          | Shape not allowlisted or provider shape ineligible                                                                        |
| 7     | `capability_unsupported`         | A required capability is not verified for this configuration                                                              |
| 8     | `opt_in_required`                | A required opt-in is missing, including both repository-owner and personal-account opt-ins for personal Codespaces        |
| 9     | `provider_max_duration_exceeded` | Request exceeds the provider maximum (720 minutes for Codespaces)                                                         |
| 10    | `per_task_duration_exceeded`     | Request exceeds `perTask.maxDurationMinutes`                                                                              |
| 11    | `per_task_budget_exceeded`       | Gross exceeds `perTask.maxCostUnits`                                                                                      |
| 12    | `workspace_concurrency_exceeded` | Workspace active/held leases + 1 exceeds its limit                                                                        |
| 13    | `tenant_concurrency_exceeded`    | Tenant active/held leases + 1 exceeds its limit                                                                           |
| 14    | `workspace_period_cap_exceeded`  | Workspace period reserved + period settled + gross exceeds its cap                                                        |
| 15    | `tenant_period_cap_exceeded`     | Tenant period reserved + period settled + gross exceeds its cap                                                           |
| 16    | `rate_missing`                   | Rate card missing                                                                                                         |
| 17    | `rate_unverified`                | Rate card not verified                                                                                                    |
| 18    | `included_quota_unknown`         | Zero-paid eligibility relies on included quota and its status is unknown                                                  |
| 19    | `included_quota_uncertain`       | Zero-paid eligibility relies on included quota that is either uncertain or known not to cover the requested configuration |
| 20    | `budgets_disabled`               | Server budget policy disabled                                                                                             |
| 21    | `paid_allowance_exceeded`        | Billable cost exceeds paid allowance, including positive billable cost where unknown coverage was not credited            |
| 22    | `quote_expired`                  | Allocation revalidation at or after `quoteExpiresAt`                                                                      |

`quote` computes a scoped, intent-bound quote with `quoteExpiresAt = evaluatedAt +
quoteValidityMinutes` from server policy; both timestamps are RFC 3339 UTC ending in
`Z`. Quote allow does not authorize or reserve anything. Repeated quote requests for
the same canonical intent do not create an allocation or extend a valid existing quote.
A fresh quote after expiry may be issued for the same unchanged intent before any
allocation; it cannot rearm a previously allocated intent.

`allocate` first checks for an existing scoped intent allocation. A replay of accepted
parameters returns the same allocation current state even after quote expiry, release,
or restart. A changed canonical intent or changed allocation parameters for an
accepted intent returns `INTENT_CONFLICT`; it does not create work. Bind canonical
parameters including scope, issue, lease, provider, repository, branch, region, shape,
duration, and the set of required capabilities; normalize capability order before
fingerprinting. For a first allocation, verify the quote binding and revalidate current
policy, usage, quota, rates, and expiry. A denial, including `quote_expired`, creates
no reservation and makes no vendor call. A distinct intent cannot acquire a second
live allocation for the same scoped lease (`INTENT_CONFLICT`).

Persist the canonical fingerprint, scoped idempotency record, initial `reserved`
allocation, and gross hold in one durable commit before any vendor allocation call.
Use guarded durable transitions across replicas, not in-process locks. Retain the
stable `allocationId`, adapter `operationId`, and vendor idempotency key before
first dispatch. The vendor key is an opaque correlation identifier, not a credential.
A dispatch marker is durable before the one vendor allocation request. After a
possible send, never reissue, even using the same key. Retain records through the
retry/observation horizon and never expire unresolved ownership or resurrect a
terminal intent on replay.

## Authoritative lifecycle

`observe` returns the current durable allocation, not a vendor command. Revisions
are monotonically increasing decimal strings, compared as integers. Replay, timeout
without new facts, and observation of unchanged state do not advance revision.
Reconcile and release optionally compare `expectedRevision` to the current durable
revision before any mutation or provider effect; mismatch is `STALE_REVISION`.
Without that guard, duplicate release returns current state without a second cleanup
or ledger release. All timestamps are RFC 3339 UTC ending in `Z`. A stale,
unavailable, partial, or mismatched vendor observation cannot establish new facts,
invalidate known facts, or release ownership. `lastObservedAt` reflects the last
accepted authoritative provider observation, or `null` if none.

| State             | Entry or exit condition                                                                                                                                                                                |
| ----------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `reserved`        | Commit holds the reservation and immutable operation IDs; no vendor allocation call yet                                                                                                                |
| `allocating`      | Dispatch marker committed; at most one call is in flight. If a restart cannot prove no send, treat it as `unknown`                                                                                     |
| `allocated`       | Authoritative evidence binds a stable `vendorId` to this operation                                                                                                                                     |
| `unknown`         | Vendor outcome ambiguous; hold across retries, releases, timeouts, and restarts. Reconcile by the recorded `operationId`, vendor idempotency key, and vendor ID if known; never issue a new allocation |
| `release_pending` | Cleanup requested, awaiting both authoritative final cleanup and final settlement                                                                                                                      |
| `released`        | Terminal. Final cleanup and final settlement recorded and hold released exactly once, or authoritative `not_allocated` and zero settlement established                                                 |
| `quarantined`     | Invariant violation, e.g. `settlement_exceeds_reservation`. No automatic release or reuse; retain ownership and budget for operator reconciliation                                                     |

An unknown allocation remains held even if release was requested. Record the
request durably; after reconciliation adopts the resource, continue the pending
release without treating it as permission for a second allocation. Authoritative
`not_allocated` evidence must prove no allocation and no future effect or charge
for that operation (not merely an empty list or a timeout); record `cleanup:
not_required`, `settlement: confirmed`, `settledCostUnits: "0"` and release once.
Cancellation before a provably undispatched operation can use the same zero-settlement
path. Target cleanup only to the exact bound resource and use a durable cleanup
request; reconcile ambiguous deletion instead of blindly resending it. Timeouts
never recycle the hold.

Cleanup is `not_required`, `pending`, `confirmed`, or `unconfirmed`; settlement
is independently `pending` or `confirmed`. A reported cost is final only with
fresh, authoritative, operation-bound settlement evidence covering all cost lines,
including delayed storage/egress charges. The settled amount is the authoritative
final gross for the same accounting basis, including covered consumption, not
merely the net invoice; zero billed does not imply zero gross. An authoritative
settled amount above the reserved worst-case enters `quarantined` with
`settlement_exceeds_reservation`, even if cleanup has completed. Otherwise only
confirmation of both obligations atomically changes reservation `held` to `released`,
decrements period reserved by the hold's gross, adds final settlement to period
settled, and frees one concurrency slot in both scopes. Duplicate proofs and release
requests do not post again. Keep the reservation record on the terminal allocation.

| Provider/mode                         | Final cleanup evidence (plus separate settlement to release)                                                       | Not proof                                                                  |
| ------------------------------------- | ------------------------------------------------------------------------------------------------------------------ | -------------------------------------------------------------------------- |
| `oracle-arm`                          | Exact instance **and** all attached block volumes deleted                                                          | Stopped, instance-only deletion, or unconfirmed volume cleanup             |
| `docker-sandboxes` included           | Exact sandbox removed, including its filesystem/volumes; only authoritative removal frees the included entitlement | Stop, pause, timeout without deletion proof, or unavailable read           |
| `docker-sandboxes` metered            | Exact sandbox removed, including its filesystem/volumes                                                            | Stop or pause, even if metered compute pauses                              |
| `github-codespaces` personal          | Exact codespace deleted, ending storage accrual; confirm final compute and storage settlement separately           | Close, stop, idle timeout, or expiration/retention setting                 |
| `cloudflare-sandboxes`, `upstash-box` | Not applicable: candidate denied before reservation, cleanup or settlement                                         | A lifecycle feature or available billing plan does not qualify a candidate |

For supported modes, stop, partial removal or failed verification leaves cleanup
`unconfirmed`; in-progress cleanup remains `pending`. Stale or unavailable observations
supply neither cleanup nor billing proof. Confirmed cleanup alone leaves the hold
pending; confirmed cleanup and in-reservation final settlement release it once.

## Provider eligibility and reference status

“Supported” is a **contract-only** classification, not a live capability, account,
quota, credential, or availability check. Unverified configuration remains ineligible.

| Provider               | Status                                                                   | Activation conditions and cost/lifecycle limits                                                                                                                                                                                                                                                                                                                                                                               |
| ---------------------- | ------------------------------------------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `oracle-arm`           | Supported, contract-only; references not reachable in authoring sandbox  | OCI Ampere A1 `VM.Standard.A1.Flex`; Always Free eligibility up to 4 OCPU/24 GB total per tenancy and shared included block-storage/egress quota. Verify configured region, shape, capacity and remaining entitlement. Account for chargeable shape/region, disk, egress and idle-resource costs. Idle Always Free resources may be reclaimed; assume neither availability nor Always Free eligibility beyond verified facts. |
| `docker-sandboxes`     | Supported, contract-only; official docs checked 2026-12-17               | Included and metered **cloud** modes. Local sandboxes run on the user's machine with no Docker-metered compute and are ineligible for this remote adapter. Require scoped entitlement, bounded TTL, zero unapproved overage and no public ports.                                                                                                                                                                              |
| `github-codespaces`    | Supported, contract-only; official docs checked 2026-12-17               | Personal Free/Pro only, with repository-owner and personal-account opt-ins, exact repository ID, allowed branch and machine/shape, verified capacity and compute **and** storage quota.                                                                                                                                                                                                                                       |
| `cloudflare-sandboxes` | Candidate, ineligible; official docs source checked 2026-12-17           | Workers Paid plan required; separate authorization and future OMP smoke required.                                                                                                                                                                                                                                                                                                                                             |
| `upstash-box`          | Candidate, ineligible; official `upstash/docs` source checked 2026-12-17 | Box/EphemeralBox not eligible; separate authorization and future OMP smoke required. Pricing page was not fetched.                                                                                                                                                                                                                                                                                                            |

### Oracle ARM

The authoring sandbox blocked the official Oracle domains (HTTP 403/certificate
failure). The reference claims above are based on the known official documentation
structure and **must be re-verified against those official pages before activation**:
[Always Free Resources](https://docs.oracle.com/en-us/iaas/Content/FreeTier/freetier_topic-Always_Free_Resources.htm),
[OCI Free Tier](https://www.oracle.com/cloud/free/), and
[compute pricing](https://www.oracle.com/cloud/compute/pricing/).

### Docker Sandboxes

Cloud metered sizes are `micro` 1 CPU/2 GiB, `small` 2/4, `medium` 4/8,
`large` 8/16, and `xl` 16/32. Pay-as-you-go bills size and running time, including
idle waiting; default TTL is 1h. `sbx +` includes one cloud sandbox per account at no
extra compute charge (`--type included`), with service-selected CPU/memory and no
deadline by default. Require an explicit bounded `--ttl` in both modes; do not allow
`--ttl none`. `--on-timeout stop|delete` selects the timeout action, but only confirmed
removal clears the included slot. Stopping pauses compute and preserves filesystem and
volumes; removal deletes the filesystem. Maintenance can pause or move a sandbox
without notice. Publishing a port creates a public HTTPS URL and is prohibited in
kickoff. Inference/model credits are a separate prepaid balance: inference must be
disabled or separately authorized; this contract does not price it. Fair use may
restrict or charge excessive pulls, data transfer, or storage. Deny unverified
fair-use exposure; require a verified enforceable cap before allowing that usage.

References: [overview](https://docs.docker.com/sandboxes/),
[local and cloud](https://docs.docker.com/sandboxes/local-and-cloud/),
[lifecycle](https://docs.docker.com/sandboxes/lifecycle/),
[billing](https://docs.docker.com/subscription-billing/plans/docker-sandboxes/),
[usage](https://docs.docker.com/sandboxes-cli/cloud/usage/),
[lifetimes](https://docs.docker.com/sandboxes-cli/cloud/lifetimes/),
[network access](https://docs.docker.com/sandboxes/network-access/),
[credentials](https://docs.docker.com/sandboxes/credentials/),
[security](https://docs.docker.com/sandboxes/security/),
and [API](https://docs.docker.com/sandboxes-api/).

### GitHub Codespaces personal

Personal Free includes 120 compute hours and 15 GB-month storage per month; Pro
includes 180 hours and 20 GB-month. Included usage is weighted by core count. Compute
rates per hour are $0.18/2-core, $0.36/4-core, $0.72/8-core, $1.44/16-core and
$2.88/32-core; storage is $0.07/GB-month and billed separately. Without a payment
method usage is blocked after quota; reaching a budget blocks creation/resume. These
provider controls do not substitute for this contract's caps. Machine types range
from 2-core/8GB/32GB to 32-core/128GB/128GB with repository, account and location
constraints. Maximum lifetime is 12 hours (720 minutes) regardless of idle timeout;
default idle timeout is 30 minutes. Close or stop does not delete; stopped codespaces
still accrue storage. Delete to end storage charges; the default 30-day inactive
auto-deletion is not cleanup evidence. Organization machine-type, idle and retention
policies only bind organization-billed codespaces; enforce personal-billed limits on
our server.

The REST API creates/lists/starts/stops/deletes and exposes machine, state, location,
and retention/idle fields. Require a server-held least-privilege fine-grained token
or GitHub App credential bound to the opted-in personal account and exact repository.
Verify that the credential can access every required lifecycle endpoint before
admission; deny if not. No broad personal token or credential exposure to agents.

References: [billing](https://docs.github.com/en/billing/concepts/product-billing/github-codespaces),
[overview](https://docs.github.com/en/codespaces/about-codespaces/what-are-codespaces),
[lifecycle](https://docs.github.com/en/codespaces/about-codespaces/understanding-the-codespace-lifecycle),
[creation](https://docs.github.com/en/codespaces/developing-in-a-codespace/creating-a-codespace-for-a-repository),
[deletion](https://docs.github.com/en/codespaces/developing-in-a-codespace/deleting-a-codespace),
[machine policy](https://docs.github.com/en/codespaces/managing-codespaces-for-your-organization/restricting-access-to-machine-types),
[idle policy](https://docs.github.com/en/codespaces/managing-codespaces-for-your-organization/restricting-the-idle-timeout-period),
[retention policy](https://docs.github.com/en/codespaces/managing-codespaces-for-your-organization/restricting-the-retention-period-for-codespaces),
[machine requirements](https://docs.github.com/en/codespaces/setting-up-your-project-for-codespaces/configuring-dev-containers/setting-a-minimum-specification-for-codespace-machines),
[REST API](https://docs.github.com/en/rest/codespaces/codespaces),
and [personal access tokens](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens).

### Cloudflare Sandboxes

Containers use microVMs; the Durable Object and container instance have distinct
lifetimes. Inactivity timeout can be up to 6h; an idle instance incurs memory and
disk costs. Destroy, main-process exit, or platform events can stop the instance.
Snapshots are public beta and expire after 30 days. Containers meters active running
usage in 10 ms increments; Workers Paid includes memory/CPU/disk usage with egress
tiers, and Workers/Durable Objects bill separately.

References: [overview](https://developers.cloudflare.com/sandbox/),
[lifetime](https://developers.cloudflare.com/sandbox/concepts/lifetime/),
[security](https://developers.cloudflare.com/sandbox/concepts/security/),
and [Containers pricing](https://developers.cloudflare.com/containers/platform/pricing/).

### Upstash Box

Box and EphemeralBox are isolated containers billed for active CPU time plus
storage. Idle auto-pause is 1h free / 6h paid; `keepAlive` requires paid and bills
open time. Sizes are small 2 vCPU/4GB/10GB, medium 4/8/20, and large 8/16/30.
EphemeralBox deletes after TTL, with both default and maximum 259200s (3 days).
Snapshots can persist separately. Environment variables are visible to code;
attach headers are proxy-injected. Verify read-only API key scope and network policy
restrictions. Tokenized browser/CDP URLs are out of scope and must not be issued.

References: [how it works](https://upstash.com/docs/box/overall/how-it-works),
[EphemeralBox](https://upstash.com/docs/box/overall/ephemeral-box),
[pricing docs](https://upstash.com/docs/box/overall/pricing),
[keep-alive](https://upstash.com/docs/box/overall/keep-alive),
[security](https://upstash.com/docs/box/overall/security),
and [pricing page (not fetched)](https://upstash.com/pricing/box).

## Future OMP smoke protocol and separate authorization

Before any Cloudflare or Upstash trial, obtain separate explicit authorization for
the exact provider, account/plan, non-zero paid allowance and budget cap, total cost
ceiling, duration, and scoped data, network and secret handling. Define a bounded
expiry and tested kill switch; prohibit public ingress. No trial is authorized now.

On the exact approved revision, record the quota and usage authorities; prove OMP
claim, execute, reconnect and cleanup with stable vendor IDs and idempotency. Include
an ambiguous acknowledgement and verify no duplicate effect, final provider deletion
and authoritative billing settlement, and zero residual resources or holds. Record
the revision and redacted evidence. Passing smoke alone does not grant eligibility:
review and accept a contract revision before enabling the provider.

## Problems and compatibility

Problems use `application/problem+json`. Branch on HTTP status and `code`, not titles.
`VALIDATION_FAILED` (400), `UNAUTHENTICATED` (401), `FORBIDDEN` (403), `NOT_FOUND`
(404), `INTENT_CONFLICT`, `STALE_REVISION`, `QUOTE_MISMATCH` (409), and
`SERVICE_UNAVAILABLE` (503) are stable. Scoped absent and foreign requests have the
same 404 shape and no protected output. Do not include raw exception text or secrets.
Provider-policy refusals are HTTP 200 typed decisions, never 500 errors; ambiguity
is HTTP 200 with `Allocation.state: unknown`. A 503 is service/authority
unavailability, not proof of no vendor allocation. Retry only with the same intent
or the same scoped operation as applicable, and do not infer an authorization from
an unfamiliar response.

`/v1` changes are additive. Response objects permit additional fields and string
vocabularies identify known values without rejecting new ones. Consumers must tolerate
unknown response fields and enum/discriminator values, preserve unknown state when
relaying it, and fail closed for any action that needs recognized authorization or
closure. Request bodies reject unknown fields, including inside the repository
object; clients must not send new optional request properties until supported by
the target revision. Changing meanings, removing fields, or requiring new request
fields needs a new major contract version.

## Local verification

After `bun install --frozen-lockfile`, run from the repository root:

```sh
node docs/contracts/worker-capacity/v1/compute/verify.mjs
```

This offline verifier checks the wire structure, fixture schema, exact decision
ordering and costs, durable lifecycle examples, cleanup and settlement matrix,
stable problems, and README links. Fixtures: [allows](example-decisions-allowed.json),
[denials](example-decisions-denied.json), [lifecycle](example-lifecycle-reservation.json),
[cleanup and settlement](example-cleanup-settlement.json), and [problems](example-problems.json).
Reference status is based on official Docker, GitHub, Cloudflare and Upstash docs
or sources consulted for the brief; Oracle official domains were blocked and need
re-verification before activation. Link checks do not fetch external pages. Review
of the exact revision and this verifier do not establish live qualification,
authorization, runtime behavior, quota, or actual vendor costs.
