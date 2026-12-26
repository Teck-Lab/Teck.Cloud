# Commerce testing modernization

## Why

Commerce's integration tests run many behaviors through one expensive stack. Split the work by test boundary and benchmark it against the same assertions, so faster feedback does not come at the cost of business, persistence, security or recovery evidence.

## What Changes

- Run independent Orders, Licensing, CustomerGateway and AdminGateway suites. Preserve two-tier purchase acceptance on the real assembled system.
- Deliver a dedicated Wolverine 7.x compatibility upgrade first. Expand only the owning PostgreSQL messaging schemas before candidate startup; preserve committed envelopes, prove rollback without removing the additions, and verify static startup, retries, duplicate handling and recovery across broker outage and restart against real persisted state. No runtime schema repair or deployment is part of this change.
- Map existing assertions to their replacement tests. Keep authorization, tenant isolation, independent/stale reads, primary-only migrations, architecture and security proof intact. Keep repository gates; no mandatory coverage report.
- Keep two bounded heavy coverage workers; test that failures are reported without abandoning queued projects, and still fail CI.
- Give agents earlier actionable failures and focused rerun commands without abandoning the queue. Integration-target PRs keep fast manifest, security and applicable application checks without KIND. Main-target PRs and pushes to main execute every selected KIND mode fresh. Manual sandbox/full/both runs remain independent of affected scope and execute fresh. Positive same-tree KIND reuse remains open as a separate outcome with its own plan review and approval; it is not part of the fresh-execution delivery.
- Compare repeat runs on equivalent Commerce scope, including elapsed time, container counts, CPU, peak memory and failures. Benchmark against 5-7 minutes without skipping checks.
- Align Teck.Cloud guidance and separately tracked Teck.AiTools guidance. Preserve existing approval gates. No deployment, rollout or change to the Commerce release line.

## Capabilities

### New Capabilities

- `commerce-testing`: codifies existing purchase, tenant/workload, replica and durable messaging behaviors this change must continue to prove. It does not introduce a new product capability.

### Modified Capabilities

- None. The existing public v1 HTTP/JSON and private v2 gRPC contracts, route ownership and persisted formats remain the compatibility baseline. The runner, benchmark, tooling and guidance changes are engineering deliverables, not new product contracts.

## Impact

- Product outcome: [Teck.Cloud #76](https://github.com/Teck-Lab/Teck.Cloud/issues/76). Teck.Cloud owns the package, fixture, test and CI changes; Teck.AiTools owns matching agent guidance on its own branch.
- Commerce landed through [#105](https://github.com/Teck-Lab/Teck.Cloud/pull/105). Reconcile only the planning files onto the main-derived `integration/teccl-45-testing-modernization-reconciled` through a reviewed planning PR; leave the legacy Commerce refs, #39 and the landed listener repair alone.
- The six existing briefs, their dependencies and remaining verification are in [tasks.md](tasks.md). Keep the ledger and #81 delivery closed, retain the accepted Wolverine migration contract and reuse the landed Commerce browser harness. Coverage reporting is optional; behavioral, security, architecture and repository checks remain required. 04R KIND reuse and live rollout are out of scope.
