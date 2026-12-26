# Proposal

## Why

A squad leader needs to know that the intended worker can accept a run before handing off an issue. Tasks also need isolated browser access without receiving provider credentials or bypassing budget limits.

## What Changes

- A1: Request, inspect, and release a durable worker lease from the Multica issue panel or agent tools. An unavailable OMP worker leaves the lease pending; fresh availability authorizes one native handoff, and completion frees the lease without stopping an active worker.
- A2: Prove that flow with a real local OMP run and exercise retry/redelivery, concurrent requests, stale readiness, cancellation, restart recovery, and cross-tenant denial.
- A3: Document lifecycle, ownership, and enforceable spending limits for Oracle ARM, included/metered Docker Sandboxes, and repository-specific personal GitHub Codespaces. Cloudflare Sandboxes and Upstash remain candidates until separate OMP smoke tests pass.
- A4: Document authenticated, task-bound CDP access for Cloudflare Browser Run, Browserbase, Kernel, Browserless, and local Chromium for private development servers, including expiry, cleanup, budget enforcement, and pre-allocation fallback.

## Remaining kickoff scope

A1/A2 still require the accepted v1 lease/handoff contract, demonstrated private fixture access, and the service, plugin and assembled proof. During K1 execution, Teck Lab Remote operates and installs a separate disposable Multica v0.16.1 instance on the assigned Coolify Worker - OMP. K1 uses a test-only companion, not K2 product code or a pre-existing shared registration. K2 remains held until K1 closes both gates. A3 (#87) remains an offline contract closure, with separate delivery and evidence holds. A4 (#89) is already delivered on integration; reuse the reviewed browser contract and check shared identity compatibility with final K1 without reopening browser implementation or provider qualification.

## Capabilities

### New Capabilities

- `local-worker-leasing`: signed, scoped pre-delegation capacity requests and recovery on the local OMP runtime (A1-A2).

### Modified Capabilities

None. A3 and A4 are reviewed contract deliverables in this kickoff, not claims of live provider behavior.

## Impact

Teck.Cloud owns the stateful service, plugin, service-owned PostgreSQL schema, and local proof. Multica remains the authority for assignment, run identity, execution and results; v0.16.1 stays unchanged, and there is no `task.queued` hook. Scope and provider credentials remain server-side. The kickoff is local only: no purchases, paid resources, public ingress or merge to `main`. The local capability contract must be accepted before runtime implementation; provider contracts do not authorize any commercial activation.
