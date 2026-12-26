# Local worker leasing delta

## Purpose

Let an authorized squad leader reserve local OMP capacity before delegating in Multica, and safely release capacity when the delegated work ends.

## ADDED Requirements

### Requirement: Scoped capacity controls

The service SHALL expose request, inspect, and release through the Multica issue panel and agent tools. It MUST verify the signed host invocation and establish workspace, tenant, issue, and actor authorization before touching lease or provider state. Unknown scope MUST fail closed.

#### Scenario: An authorized request has no available worker

- **WHEN** an authorized actor requests capacity for an issue whose intended worker is unavailable
- **THEN** the panel and tools show the same pending lease without returning a handoff grant or creating a Multica run.

#### Scenario: Unauthorized issue or turn

- **WHEN** a caller supplies an issue or lease outside the authorized issue (including another issue in the same tenant), invokes claim or receipt from a different turn of the same agent, or presents invalid, stale or replayed proof
- **THEN** the operation cannot expose protected lease data, create or change work, or provide a handoff grant.

#### Scenario: A shared business refusal reaches both clients

- **WHEN** an actor authorized to inspect the fixture issue requests a missing lease in that scope through the panel or the agent tool
- **THEN** both surfaces report the versioned `not_found` business result, distinguishable from generic auth or transport failure, without disclosing any other scope.

#### Scenario: Claim refusals stay on the authorized leader tool

- **WHEN** the authorized leader turn calls claim before readiness, with a stale generation, or after the claim was consumed
- **THEN** the leader tool reports the corresponding `not_ready`, `stale_generation`, or `claim_consumed` business result without a grant. The panel exposes no claim action, and a caller lacking claim authority receives only a generic safe failure without protected output.

### Requirement: One native handoff per lease

A managed handoff SHALL require fresh authoritative admission evidence, an exclusive lease, and a single-use claim bound to the exact leader turn. The trusted task-local sender MUST verify the binding and durably consume the claim's send authorization. Only definite consumption by that invocation permits one native call. Multica owns all native attempts; ordinary native permissions are unchanged.

#### Scenario: Native handoff is verified on a private fixture

- **WHEN** kickoff verification exercises native handoff on the assigned OMP worker
- **THEN** it uses a disposable private Multica instance selected by required capabilities, independent of host release, with fixture identities, credentials, data and runtime registrations isolated from shared installations. The installed surface and native evidence are verified before durable service acceptance, without changing shared settings or other runs.

#### Scenario: Runtime becomes available

- **WHEN** the worker has a fresh online observation, an eligible matching agent and free reserved capacity, and the authorized leader claims the handoff
- **THEN** in the successful fixture one native Multica handoff starts one causally linked worker run; another claim or replay cannot submit again for the same intent. A native retry on failure does not consume another grant.

#### Scenario: The original grant is presented again after an uncertain send

- **WHEN** a managed send credential is reused after its authorization was consumed, including when the native acknowledgement was lost or the sender restarted
- **THEN** the managed sender does not call Multica again, even if the caller did not request another claim and supplies the same native idempotency key. Uncertain consumption itself permits no native call. The lease stays held for authoritative reconciliation.

#### Scenario: Contention or stale readiness

- **WHEN** two requests contend for the last slot or a ready observation becomes untrustworthy before claim
- **THEN** no second slot or stale grant can be used, and the affected request is pending until fresh eligibility is established.

#### Scenario: Acknowledgement is lost

- **WHEN** native handoff may have been accepted but there is no reliable acknowledgement
- **THEN** the lease stays reserved while the outcome is reconciled; timeout, retry and restart do not submit another native delegation. Authoritative proof linking the exact leader run, comment and worker trigger can adopt the run without another submission.

### Requirement: Durable recovery and safe release

The service SHALL recover requests, lease ownership, and pending work after restart. Cancellation before handoff SHALL prevent delegation. After the handoff attempt, release MUST preserve active or unverified work, and release of the borrowed local lease MUST NOT stop, restart, or reconfigure the runtime.

#### Scenario: Redelivery after a restart

- **WHEN** a request, work delivery, or terminal notification is repeated after the service restarts
- **THEN** the same lease and intent are recovered, no duplicate provider action or handoff occurs, and verified closure of all native attempts permits release exactly once.

#### Scenario: Cancellation competes with handoff

- **WHEN** an authorized release or cancellation races with the claim
- **THEN** cancellation before claim prevents handoff, or after claim leaves the lease protected until the outcome is known and all native attempts are closed.

#### Scenario: Parent attempt failed but a native retry is still open

- **WHEN** the initial or any subsequent attempt is terminal but a related native retry is queued, deferred, dispatched, running, waiting for a local directory, or may still be created
- **THEN** release cannot recycle that held slot, including after service restart or even after a visible successor ends if further retry creation is unresolved.

#### Scenario: A descendant falls outside the approved observer scope

- **WHEN** the host-owned observer finds a native descendant outside the authorized fixture scope while traversing the lineage
- **THEN** it reports only that closure cannot be certified, without disclosing foreign identifiers, metadata or topology. The service retains the lease across restart, and neither a partial visible lineage nor elapsed time authorizes another handoff or a release.

#### Scenario: A native retry completes a proven closed lineage

- **WHEN** Multica commits a failed attempt and its native retry together, the retry completes, and authoritative evidence establishes that this lineage has no remaining retry, delivery, follow-up, or cleanup obligation
- **THEN** the service releases the held slot once, including after service restart, without a second managed handoff or disruption to other work.
