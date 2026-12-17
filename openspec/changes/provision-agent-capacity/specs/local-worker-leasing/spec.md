# Local worker leasing delta

## Purpose

Let an authorized squad leader reserve local OMP capacity before delegating in Multica, and safely release capacity when the delegated work ends.

## ADDED Requirements

### Requirement: Scoped capacity controls
The service SHALL expose request, inspect, and release through the Multica issue panel and agent tools. It MUST verify the signed host invocation and establish workspace, tenant, issue, and actor authorization before touching lease or provider state. Unknown scope MUST fail closed.

#### Scenario: An authorized request has no available worker
- **WHEN** an authorized actor requests capacity for an issue whose intended worker is unavailable
- **THEN** the panel and tools show the same pending lease without returning a handoff grant or creating a Multica run.

#### Scenario: Cross-tenant or unverified caller
- **WHEN** a caller supplies another tenant's issue or lease identifier, missing issue authority, or an invalid, stale, or replayed signature
- **THEN** the call is denied without exposing protected lease data or causing a lease, job, or provider change.

### Requirement: One native handoff per lease
A handoff SHALL require a fresh authoritative observation of the matching available OMP runtime and eligible agent, and a single-use handoff claim. Multica SHALL own the resulting assignment and run. The same intent MUST NOT trigger a second native delegation after retry or an ambiguous acknowledgement.

#### Scenario: Runtime becomes available
- **WHEN** the worker has a fresh online observation, an eligible matching agent and free reserved capacity, and the authorized leader claims the handoff
- **THEN** one native Multica handoff starts one matching run; another claim or replay cannot start a second run for the same intent.

#### Scenario: Contention or stale readiness
- **WHEN** two requests contend for the last slot or a ready observation becomes untrustworthy before claim
- **THEN** no second slot or stale grant can be used, and the affected request is pending until fresh eligibility is established.

#### Scenario: Acknowledgement is lost
- **WHEN** native handoff may have been accepted but there is no reliable acknowledgement
- **THEN** the lease stays reserved while the outcome is reconciled; timeout, retry, and restart do not submit another native delegation. A uniquely correlated run can be adopted without delegation.

### Requirement: Durable recovery and safe release
The service SHALL recover requests, lease ownership, and pending work after restart. Cancellation before handoff SHALL prevent delegation. After the handoff attempt, release MUST preserve active or unverified work, and release of the borrowed local lease MUST NOT stop, restart, or reconfigure the runtime.

#### Scenario: Redelivery after a restart
- **WHEN** a request, work delivery, or terminal notification is repeated after the service restarts
- **THEN** the same lease and intent are recovered, no duplicate provider action or handoff occurs, and a confirmed terminal run permits release exactly once.

#### Scenario: Cancellation competes with handoff
- **WHEN** an authorized release or cancellation races with the claim
- **THEN** cancellation before claim prevents handoff, or after claim leaves the lease protected until the outcome is known and the run is terminal.

#### Scenario: Worker still has active work
- **WHEN** the exact delegated run is still queued, dispatched, running, or waiting for a local directory, or its status is unknown
- **THEN** release cannot recycle that held slot; when that run is confirmed terminal, the service frees the lease without stopping the runtime or disrupting any other active run.
