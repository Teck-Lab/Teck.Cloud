# Managed PostgreSQL protection

## Purpose

Make purchased capacity and protection observable and prove recovery without endangering other tenants or historical records.

## ADDED Requirements

### Requirement: Capacity and protection report observed facts
The system SHALL reconcile purchased storage expansion, replicas and protection to observed state, distinguishing requested, pending, degraded and verified values. It SHALL NOT promise shrink, exact file retention or unproven recovery. Retained points SHALL reserve quota atomically and preserve the required backup chain. Downgrades SHALL disclose loss, effective date and grace before approval and SHALL NOT silently delete retained points.

#### Scenario: Manual quota race during degraded WAL archive
- **WHEN** two requests compete for the last permitted point and WAL continuity is unavailable
- **THEN** at most one quota slot is reserved, failed attempts can be reconciled or released, and no request displays a recovery point that is not restorable.

#### Scenario: Capacity change is only partially observed
- **WHEN** a storage expansion or replica change is accepted but the PVC or required replica is not ready
- **THEN** the product exposes both desired and observed values and does not present the change as usable.

### Requirement: Recovery validates a replacement before cutover
Recovery SHALL authorize a target and backup or UTC time against verified coverage. Dedicated recovery SHALL isolate a replacement cluster with its own archive identity; shared recovery SHALL extract only the selected tenant and product from a private copy. Restore or move SHALL validate the replacement, fence the source and switch the binding atomically. Preserve a documented rollback window; after new writes, reversion SHALL require reconciliation or forward recovery.

#### Scenario: Dedicated restore from an earlier recovery point
- **WHEN** an authorized recovery is requested before a known committed record and the selected point is covered
- **THEN** earlier records survive, later records do not, roles, credentials, schema and service compatibility are checked, and replay cannot duplicate prior commercial effects.
- **AND** the original stays isolated while the replacement's own recovery chain is proved, and recovery point and elapsed time are recorded.

#### Scenario: A shared source contains two tenants
- **WHEN** one tenant is recovered or moved from that source
- **THEN** only that tenant's records and dependencies are included, unaffected customers stay available, and no shared physical backup is exposed or installed over live customers.

### Requirement: Recovery reconciles external effects outside the restore boundary
The system SHALL close source write and dispatch admission, drain writes and drain or durably hold admitted dispatch before final reconciliation. It SHALL reconcile against final outbox and non-restored evidence before opening replacement work. Completed effects SHALL NOT repeat, eligible pending work SHALL survive, and held keys SHALL NOT redeliver until resolved.

#### Scenario: The restored outbox disagrees with durable evidence
- **WHEN** a restore makes a completed effect look pending, still-pending work must resume, and another effect has an indeterminate outcome
- **THEN** the completed effect is not repeated, eligible pending work completes once, and the indeterminate effect remains held with an operator-visible reason until reconciled.

#### Scenario: An admitted source effect completes after the preliminary scan
- **WHEN** the receiver accepts a source effect after the preliminary scan and its acknowledgement is delayed through source dispatch closure
- **THEN** final reconciliation prevents duplicate delivery on the replacement, preserves other eligible pending work, and keeps any unresolved key held across restart.

### Requirement: Retirement preserves audit and commercial history
Retirement SHALL close write admission and drain admitted writes before cleanup. The system SHALL preserve a terminal fence and tombstone across retries so stale writers and authorization cannot recreate access. Order and license history and retention holds SHALL survive. Automated purge and live deletion are not authorized.

#### Scenario: Retirement is interrupted on a shared database
- **WHEN** an approved disposable retirement pauses after fencing and a delayed worker still has the shared runtime credential and old revision
- **THEN** the worker cannot commit, an unaffected purchase can still write, and resumed cleanup retains the terminal fence, holds and history.
