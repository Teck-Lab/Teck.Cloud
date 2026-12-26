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
plan; offline compatibility with the landed K1.1 lease contract is verified for UUID issue,
lease, and intent identifiers, disjoint routes, and separate workload authorization. A K1
lease UUID remains an opaque parent lease selector, not a compute grant.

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
problem (`code: NOT_FOUND`), with no protected output. Quote lookups and accepted-intent
lookups are scoped too; neither may disclose records outside that scope.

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
is not an eligible rate/quota fact. Sum lines as `grossCostUnits`. Where zero-paid
eligibility relies on included quota, credit only verified, known coverage for
this exact provider account, entitlement, and configuration. Each cost-line `kind`
(`compute`, `storage`, `egress`) has its own `includedQuota.remainingByKind` bucket
in native units, normalized to the line's unit (one billing unit and conservative
rate per kind). Missing means zero. Within each kind, credit at most the lesser of
usage and remaining quantity, converted at the line rate. Sum the covered costs as
`includedCostUnits`; `billableCostUnits = grossCostUnits - includedCostUnits`.
Compute surplus cannot cover storage or egress; `coversConfiguration: false` or
unknown or uncertain coverage credits nothing. Require a verified provider-side
hard no-overage control for qualifying charges when relying on included quota. An
adapter's own ledger or a point-in-time quota read cannot prevent outside consumers
from exhausting shared quota between acceptance and dispatch.

Kickoff has **zero paid allowance** (`paidAllowanceCostUnits: "0"`). Separate server
limits are `perTask.maxDurationMinutes` and `perTask.maxCostUnits`,
`workspace.maxConcurrentLeases` and `workspace.periodCapCostUnits`, and
`tenant.maxConcurrentLeases` and `tenant.periodCapCostUnits`. Use gross, not billable,
for task and period caps, even for included capacity. For `perTask.maxDurationMinutes`,
cumulative task duration is the admitted `durationMinutes` of prior released allocations
that were dispatched and bound to a resource on the same scoped `(issueId, leaseId)` plus
incoming duration; exceeding the cap denies `per_task_duration_exceeded`. Unsent holds
cancelled without dispatch and allocations proven not allocated expose no runtime. For
`perTask.maxCostUnits`, cumulative task cost is the final settled gross of prior released
allocations on the same scoped `(issueId, leaseId)` plus incoming gross; exceeding the cap
denies `per_task_budget_exceeded`. Durable cumulative task accounting must demonstrate
both exposures; if duration or cost history is unavailable or incomplete, deny the
corresponding rule instead of treating prior exposure as zero. Count each held lease once
in each applicable scope; evaluate period reserved + period settled + the new gross.
Allocate atomically against both scopes' counters and any shared entitlement. Record
the applicable accounting periods on the hold; time or period rollover does not clear
ownership, concurrency, unresolved exposure, or a scope suspension. Each scope also
tracks `periodBillableCostUnits` independently of settled gross and a durable `suspended`
flag. New counters start at zero and new scopes are not suspended. Admission denies if
either scope has confirmed positive billable spend or is suspended. A scope without
enabled budgets denies.

Evaluate all applicable rules, in this order, without short-circuiting. If no verified
rate exists, gross-dependent comparisons are not applicable (do not substitute zero).
Return the exact ordered failing codes; an allow has an empty list, and a denial has
no quote or reservation:

| Order | Code                             | Failure condition                                                                                                                 |
| ----- | -------------------------------- | --------------------------------------------------------------------------------------------------------------------------------- |
| 1     | `provider_not_qualified`         | Candidate or absent from the supported table                                                                                      |
| 2     | `provider_mode_invalid`          | Mode not supported for this provider                                                                                              |
| 3     | `provider_not_allowlisted`       | Provider not allowlisted for this scope                                                                                           |
| 4     | `repository_not_allowlisted`     | Exact `(host, owner, name, repositoryId)` tuple not allowlisted                                                                   |
| 5     | `branch_not_allowed`             | No exact ref or explicitly configured prefix matches the canonical ref                                                            |
| 6     | `region_not_allowlisted`         | Region not allowlisted or provider region ineligible                                                                              |
| 7     | `shape_not_allowlisted`          | Shape not allowlisted or provider shape ineligible                                                                                |
| 8     | `capability_unsupported`         | A mandatory server control or a caller-required capability is not verified                                                        |
| 9     | `opt_in_required`                | Codespaces lacks either repository-owner or personal-account opt-in                                                               |
| 10    | `provider_max_duration_exceeded` | Request exceeds the provider maximum or configured runtime deadline                                                               |
| 11    | `execution_deadline_unbounded`   | Invalid or absent runtime/cleanup bound, unverified deletion control, or verified price lacking storage coverage through deletion |
| 12    | `volume_cleanup_unverified`      | Allocation-owned persistent volumes have no verified disposal control                                                             |
| 13    | `per_task_duration_exceeded`     | Cumulative task duration exceeds `perTask.maxDurationMinutes`, or cumulative duration history is unavailable                      |
| 14    | `per_task_budget_exceeded`       | Cumulative task gross exceeds `perTask.maxCostUnits`, or cumulative cost history is unavailable                                   |
| 15    | `workspace_concurrency_exceeded` | Workspace active/held leases + 1 exceeds its limit                                                                                |
| 16    | `tenant_concurrency_exceeded`    | Tenant active/held leases + 1 exceeds its limit                                                                                   |
| 17    | `workspace_period_cap_exceeded`  | Workspace period reserved + period settled + gross exceeds its cap                                                                |
| 18    | `tenant_period_cap_exceeded`     | Tenant period reserved + period settled + gross exceeds its cap                                                                   |
| 19    | `rate_missing`                   | Rate card missing                                                                                                                 |
| 20    | `rate_unverified`                | Rate card not verified                                                                                                            |
| 21    | `included_quota_unknown`         | Zero-paid eligibility relies on included quota and its status is unknown                                                          |
| 22    | `included_quota_uncertain`       | Relied-on quota is uncertain or known not to cover the configuration                                                              |
| 23    | `no_overage_control_required`    | Relied-on quota lacks verified hard no-overage control                                                                            |
| 24    | `scope_suspended`                | Workspace or tenant is suspended or has confirmed positive billable spend                                                         |
| 25    | `budgets_disabled`               | Server budget policy disabled                                                                                                     |
| 26    | `paid_allowance_exceeded`        | Billable cost exceeds the zero paid allowance                                                                                     |
| 27    | `quote_expired`                  | Allocation revalidation at or after `quoteExpiresAt`                                                                              |

`quote` computes a scoped, intent-bound quote with `quoteExpiresAt = evaluatedAt +
quoteValidityMinutes` from server policy; both timestamps are RFC 3339 UTC ending in
`Z`. Quote allow does not authorize or reserve anything. Repeated quote requests for
the same canonical intent do not create an allocation or extend a valid existing quote.
A fresh quote after expiry may be issued for the same unchanged intent before any
allocation; it cannot rearm a previously allocated intent.

After scope authorization, `allocate` uses this precedence:

1. If this scoped intent already has an accepted allocation, matching accepted
   `quoteId` and parameters replay its current snapshot, even after expiry, release,
   or restart. For a provably never-dispatched `reserved` hold, a matching replay at or
   after `expiresAt` first applies the due cancellation and returns the released snapshot;
   repeats neither return quota again nor hold it. Any difference returns
   `INTENT_CONFLICT` without looking up the quote.
2. Otherwise resolve the quote only inside the authorized scope. Missing and foreign
   quotes, and local quotes bound to a different lease or intent, return the same
   generic `QUOTE_MISMATCH` before testing for a live-lease conflict. Never query
   another scope to distinguish a foreign quote from a missing one.
3. If another live (not `released`) allocation exists for the same scoped lease,
   return `INTENT_CONFLICT`. Otherwise revalidate current policy, usage, provider
   facts, quota, rates, and expiry. Changed provider identity pins return
   `QUOTE_MISMATCH`. If quota has changed or been consumed, return the applicable
   ordered decision reasons (including `paid_allowance_exceeded` when billable is
   positive), or `QUOTE_MISMATCH` if revalidation would otherwise allow it.

Bind canonical parameters including scope, issue, lease, provider, repository,
branch, region, shape, duration, and the set of required capabilities; normalize
capability order before fingerprinting. Pin the verified opaque `accountId`,
provider mode, `entitlementId`, quota facts and `noOverageControl` to the quote and
accepted operation; keep these server-side. Revalidate them at allocation and hold
native units by kind atomically against the shared entitlement and both budget
scopes. Do not silently substitute another account, mode, or entitlement. A denied
or conflicting request creates no reservation and makes no vendor call. Return
provably unused native quota once to the admitted billing binding, never to a
replacement entitlement. Do not return consumed quota without authoritative quota
evidence. A replay that applies due expiry cancellation returns unused quota once;
every other accepted replay neither holds nor returns quota again.

Persist the canonical fingerprint, scoped idempotency record, initial `reserved`
allocation, and gross hold in one durable commit before any vendor allocation call.
Use guarded durable transitions across replicas, not in-process locks. Retain the
stable `allocationId`, adapter `operationId`, and vendor idempotency key before
first dispatch, together with the admitted account, mode, and entitlement. Persist
`vendorId` as the immutable resource binding when authoritative allocation evidence
identifies the resource. The vendor key is an opaque correlation identifier, not a
credential. A dispatch marker is durable before the one vendor allocation request.
Only an unreleased, unexpired `reserved` allocation can win this transition, and
current account, mode, and entitlement must exactly match the admitted pins. Drift
returns `QUOTE_MISMATCH` without mutation or a vendor call. After a possible send,
never reissue, even using the same key. Retain records through the
retry/observation horizon and never expire unresolved ownership or resurrect a
terminal intent on replay.

### Execution and deletion bounds

Server facts must give positive runtime and cleanup deadline minutes and verified
`deletionControl` for the exact configuration. The request fits both the provider
maximum (720 minutes for Codespaces) and `runtimeDeadlineMinutes`, which itself
cannot exceed that maximum. The proposal's `expiresAt` is `evaluatedAt + durationMinutes`;
`cleanupDeadlineAt` is `expiresAt + cleanupDeadlineMinutes`. On acceptance, compute
these once from the allocation revalidation time (the durable `heldAt`); dispatch,
observation, restart, and replay cannot extend them. The wire `Allocation` carries
both deadlines in its `reservation`.

Bound execution and access at `expiresAt`, including during service outage; revoke
access and durably drive cleanup without a caller request at or after that time.
Configure the provider cutoff for the absolute deadline (or less than the remaining
runtime at dispatch if expressed as a relative TTL). Never grant access to a resource
adopted after that cutoff.
Use verified controls that bound execution and final deletion across restart, not
an idle timeout, an in-memory timer, a best-effort delete call, or a retention setting.
Price storage from the start of the reservation through `cleanupDeadlineAt`, including
stopped time and storage on attached resources. Each storage line must cover at
least request duration plus the cleanup window and conservatively round up the
maximum storage over that time in the verified billing unit. The fixture
`storageBasis` checks `quantity * billingWindowMinutes >= maxUnits * pricedThroughMinutes`;
a configuration with no storage exposure must explicitly prove zero storage exposure.
Apply conservative bounds to other chargeable exposure too. Deny when exposure
during cleanup cannot be bounded. At or after a held allocation's `cleanupDeadlineAt`,
if dispatch may have occurred and cleanup is not confirmed, suspend both scopes and
continue reconciling. Process all such due suspensions before fresh quote or allocation
admission, including on another intent and even if no expiry or recovery sweep has run.
A provably never-dispatched `reserved` hold does not trigger deletion-deadline
suspension; it still counts against admission limits until cancelled. The first
recovery at or after `expiresAt` cancels it with zero settlement and releases the hold
and quota without vendor calls or suspension. This includes recovery at
`cleanupDeadlineAt` and a matching accepted `allocate` replay; repeated replays do not
return quota again.
For possible vendor exposure, the deadline never proves deletion, ends vendor
charges, releases a hold, or clears a suspension.

## Authoritative lifecycle

`observe` returns the current durable allocation without mutation. It neither
processes deadlines nor sends queued cleanup, including after a crash. Revisions
are monotonically increasing decimal strings, compared as integers. Replay that does
not apply a due transition, timeout without new facts, and observation of unchanged
state do not advance revision; a matching replay that cancels an expired unsent hold
advances it once for that release.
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
| `quarantined`     | Confirmed gross overrun or paid spend. No automatic release or reuse; retain ownership and budget for operator reconciliation.                                                                         |

Release and dispatch are competing durable transitions. If release wins while
`reserved`, cancel the provably unsent operation with no vendor call. Release the
hold and return unused native quota by kind exactly once to the admitted billing
binding (`accountId`, mode, `entitlementId`), even if the current pins have changed.
Never credit the replacement binding. If dispatch wins, release records its request while
`allocating` or `unknown` and keeps the hold. Timeout or restart after possible send
moves `allocating` to `unknown` without clearing the request. Authoritative adoption
of the exact resource then binds `vendorId` and enters `release_pending` with one
durable cleanup command in the same transition; it does not wait for a second
release. Release against `allocated` enters the same cleanup path; release against
`release_pending`, `released`, or `quarantined` is idempotent. Runtime expiry uses
the same fence and cleanup path even if the vendor resource is not yet known.

Authoritative `allocated` and `not_allocated` evidence must match the admitted
`billingBinding` (`accountId`, mode, `entitlementId`) and `operationId`. For a known
resource, `allocated` evidence must also match the bound `vendorId`. A mismatch
returns `QUOTE_MISMATCH` without adoption, closure, or a cleanup command or send.
Cleanup and settlement observations must match the admitted billing binding and
operation ID and, when known, the bound vendor ID. Ignore mismatched observations
without changing the snapshot or revision, posting to the ledger, suspending scopes,
or sending cleanup. These evidence fields are server-side, not client inputs.

Authoritative `not_allocated` evidence must prove no allocation and no future effect
or charge (not merely an empty list or a timeout). It and provably unsent cancellation
close with `cleanup: not_required`, `settlement: confirmed`, and both `settledCostUnits`
and `settledBillableCostUnits` set to `"0"`. Both return unused quota to the admitted
binding. When cleanup is required, persist the cleanup command and its send marker
against the exact bound resource. Send only when the current account,
mode, and entitlement match the admitted pins. Drift leaves the command queued
without a provider call; after restoration, recovery sends the queued command once.
Recovery reconciles ambiguous deletion rather than blindly sending cleanup twice.
Timeouts never recycle the hold.

Cleanup is `not_required`, `pending`, `confirmed`, or `unconfirmed`; settlement
is independently `pending` or `confirmed`. A reported cost is final only with
fresh, authoritative, operation-bound settlement evidence covering all cost lines,
including delayed storage/egress charges. `settledCostUnits` is final gross, including
covered consumption, and `settledBillableCostUnits` is the independently confirmed
final paid charge; either may be unknown (`null`). Zero billed does not imply zero
gross. Settlement is `confirmed` only when both figures are authoritative.

Gross above the hold yields `settlement_exceeds_reservation`; a positive final paid
charge yields `paid_spend_incurred` even within the hold (gross overrun takes precedence
when both apply). Act as soon as either immutable final figure proves a violation:
keep the hold, suspend both scopes, and post newly confirmed billable spend once to
both scopes, including when it arrives after quarantine. While still `allocated`,
record final gross and paid charges independently and keep `allocated` with cleanup
`pending`; ignore any deletion proof in that observation. Release or expiry starts
cleanup separately. Once cleanup is requested, a settlement violation quarantines the
allocation on settlement reconciliation; continue reconciling outstanding cleanup and
billing facts. Otherwise, confirmed cleanup and settlement with gross within the
hold and zero paid charge atomically release the hold, move the final gross into
period settled, and free one concurrency slot in each scope. Duplicate proofs and
release requests do not post again. Keep the reservation record on the terminal allocation.

| Provider/mode                         | Final cleanup evidence (plus separate settlement to release)                                                              | Not proof                                                                  |
| ------------------------------------- | ------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------- |
| `oracle-arm`                          | Exact instance **and** all attached block volumes deleted                                                                 | Stopped, instance-only deletion, or unconfirmed volume cleanup             |
| `docker-sandboxes` included           | Exact sandbox removed and all allocation-owned persistent volumes disposed; sandbox removal alone frees the included slot | Stop, pause, timeout, or removal with surviving owned volumes              |
| `docker-sandboxes` metered            | Exact sandbox removed and all allocation-owned persistent volumes disposed                                                | Stop, pause, or removal with surviving owned volumes                       |
| `github-codespaces` personal          | Exact codespace deleted, ending storage accrual; confirm final compute and storage settlement separately                  | Close, stop, idle timeout, or expiration/retention setting                 |
| `cloudflare-sandboxes`, `upstash-box` | Not applicable: candidate denied before reservation, cleanup or settlement                                                | A lifecycle feature or available billing plan does not qualify a candidate |

For supported modes, stop, partial removal or failed verification leaves cleanup
`unconfirmed`; in-progress cleanup remains `pending`. Stale or unavailable observations
supply neither cleanup nor billing proof. Confirmed cleanup alone leaves the hold
pending; confirmed cleanup and in-reservation, zero-paid final settlement release it once.

## Provider eligibility and reference status

“Supported” is a **contract-only** classification, not a live capability, account,
quota, credential, or availability check. Unverified configuration remains ineligible.

| Provider               | Status                                                                   | Activation conditions and cost/lifecycle limits                                                                                                                                                                                                                                      |
| ---------------------- | ------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `oracle-arm`           | Supported, contract-only; official Oracle terms cited as of 2026-12-26   | Mode `always_free`; verify scoped OCI Ampere A1 `VM.Standard.A1.Flex` region, shape, capacity and remaining entitlement, including attached block-storage, egress and idle-resource costs. Mandatory: `private-network`, `bounded-ttl`.                                              |
| `docker-sandboxes`     | Supported, contract-only; official docs checked 2026-12-17               | Modes `included` and `metered` in **cloud** only, never local. Verify scoped entitlement and zero overage. Mandatory: `bounded-ttl`, `no-public-ports`.                                                                                                                              |
| `github-codespaces`    | Supported, contract-only; official docs checked 2026-12-17               | Mode `personal` (Free/Pro) only. Both repository-owner and personal-account opt-ins apply to any Codespaces request, regardless of proposed mode. Verify exact repository ID, branch, machine, capacity, compute **and** storage quota. Mandatory: `no-public-ports`, `bounded-ttl`. |
| `cloudflare-sandboxes` | Candidate, ineligible; official docs source checked 2026-12-17           | Workers Paid plan required; separate authorization and future OMP smoke required.                                                                                                                                                                                                    |
| `upstash-box`          | Candidate, ineligible; official `upstash/docs` source checked 2026-12-17 | Box/EphemeralBox not eligible; separate authorization and future OMP smoke required. Pricing page was not fetched.                                                                                                                                                                   |

The mode allowlist and mandatory controls are server policy, even when the caller's
`requiredCapabilities` is empty. Caller requirements may add to these controls,
never replace them. The candidate mode does not qualify a provider.

### Oracle ARM

Official Oracle terms cited as of 2026-12-26: [Always Free Resources](https://docs.oracle.com/en-us/iaas/Content/FreeTier/freetier_topic-Always_Free_Resources.htm)
documents A1 home-region shape limits (excluding Chuncheon), 1,500 OCPU-hours and
9,000 GB-hours monthly, 200 GB of combined home-region boot/block volume storage,
five combined backups, and possible idle reclamation. Use actual billable volume
size, not the differing nominal sizes in that reference. [Oracle networking](https://www.oracle.com/cloud/networking/)
describes public egress limits. [Instance termination](https://docs.oracle.com/en-us/iaas/Content/Compute/Tasks/terminatinginstance.htm)
and [stopped-instance billing](https://docs.oracle.com/en-us/iaas/Content/Compute/Tasks/resource-billing-stopped-instances.htm)
distinguish retained volumes and stopped compute from final deletion and settlement.

These are official published contract citations, not live verification. Published
limits do not establish tenant entitlement, remaining allowance, regional capacity,
or settlement. Admission fails closed without fresh verified facts for the exact
account, A1 shape and region, remaining quota, and all chargeable exposure through
deletion. Stopping an instance or retaining any attached volume is not cleanup proof.

### Docker Sandboxes

Cloud metered sizes are `micro` 1 CPU/2 GiB, `small` 2/4, `medium` 4/8,
`large` 8/16, and `xl` 16/32. Pay-as-you-go bills size and running time, including
idle waiting; default TTL is 1h. `sbx +` includes one cloud sandbox per account at no
extra compute charge (`--type included`), with service-selected CPU/memory and no
deadline by default. Require an explicit bounded `--ttl` in both modes; do not allow
`--ttl none`. `--on-timeout stop|delete` selects the timeout action, but only confirmed
removal clears the included slot. Stopping pauses compute and preserves the sandbox
filesystem. Removing the sandbox deletes its filesystem but is not proof of disposal
of independent cloud persistent volumes. Exclude allocation-owned persistent volumes
unless disposal is verified and storage is priced through disposal; require evidence
that all owned volumes were disposed in addition to sandbox removal before cleanup
is confirmed. The included slot and budget hold are separate. Metered cloud is
eligible only where verified coverage and an enforceable no-overage control (or no
paid exposure) make the worst-case billable amount zero. Fixture rates and coverage,
including the metered allow, describe hypothetical verified facts, not a Docker offer.
Maintenance can pause or move a sandbox without notice. Publishing a port creates a
public HTTPS URL and is prohibited in
kickoff. Inference/model credits are a separate prepaid balance: inference must be
disabled or separately authorized; this contract does not price it. Fair use may
restrict or charge excessive pulls, data transfer, or storage. Deny unverified
fair-use exposure; require a verified enforceable cap before allowing that usage.

References: [overview](https://docs.docker.com/sandboxes/),
[local and cloud](https://docs.docker.com/sandboxes/local-and-cloud/),
[lifecycle](https://docs.docker.com/sandboxes/lifecycle/),
[persistent volumes](https://docs.docker.com/sandboxes-cli/cloud/usage/#use-persistent-volumes),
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
Link checks validate the presence of the official provider citations, including the
Oracle terms from the approved design dated 2026-12-26, without fetching external
pages or calling providers. Review and offline verification do not establish live
qualification, authorization, tenant entitlement, remaining quota, regional
availability, runtime behavior, or final vendor settlement.
