# Service fleet delivery

## Purpose

Release compatible service images across database placements without depending on the Provisioning process or conflating API and worker traffic.

## ADDED Requirements

### Requirement: One service-owned migration path
A service SHALL run the same digest and one-target migration mode for fresh, eligible previously migrated and recovered targets, using a scoped migrator. It SHALL report EF and durable messaging outcomes separately, not run API or intake work, and safely repeat against the same target. Incompatible historical schemas SHALL remain held for a separately approved migration rather than reset or history rewrite.

#### Scenario: Messaging migration fails after EF commits
- **WHEN** the messaging resource setup fails on a compatible target after EF succeeds
- **THEN** readiness stays blocked, the result records the distinct failure, and rerunning preserves committed EF history and durable messages while completing the missing step.

### Requirement: Fleet releases verify inventory and active compatibility independently
The release SHALL discover and reconcile a complete trusted inventory even with Provisioning offline. It SHALL snapshot target identity and revision, classify excluded lifecycle states, canary first, enforce bounded concurrency and per-target locks and retain target outcomes. Missing, inaccessible or incompatible targets SHALL block traffic promotion; late candidates SHALL meet current and pending compatibility before activation. Retry SHALL not repeat successful work unnecessarily.

#### Scenario: An inventory query succeeds but omits targets
- **WHEN** the runner has partial listing authority, a label is missing, or a target is ambiguous
- **THEN** it fails completeness verification and does not mark the release compatible.

#### Scenario: A purchase arrives during a rollout with a failing canary
- **WHEN** provisioning observes a late target while a fleet release is blocked
- **THEN** the target cannot activate with an incompatible schema, successful migrations remain recorded and stable traffic remains on a compatible release.

### Requirement: API traffic and worker intake roll independently
Public HTTP and private gRPC SHALL use approved stable/canary routes; private gRPC SHALL preserve backend TLS, HTTP/2, deadlines and service authorization and reject direct bypass. API replicas SHALL NOT consume external business queues or run schedules; workers SHALL safely drain and redeliver and retain durable outbound behavior. Failed analysis SHALL return traffic to the compatible stable version without destructive schema reversal.

#### Scenario: Zero-weight canary and interrupted worker
- **WHEN** a zero-weight API canary is running and a worker stops during processing
- **THEN** the API consumes no queue items, and a compatible worker redelivers unfinished work without a duplicate business effect.

#### Scenario: Canary analysis fails after additive migration
- **WHEN** the authorized rollout sees failed analysis, invalid backend trust or an incompatible target
- **THEN** it does not promote incompatible traffic; the stable version keeps serving on the expanded schema and queued older messages remain supported.
