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

### Requirement: Retirement preserves audit and commercial history
The system SHALL distinguish suspension, cancellation, credential revocation, retention holds, retirement and authorized final deletion. It SHALL persist a tombstone or equivalent non-secret evidence that prevents old events or stale bindings from recreating access. Order and license history SHALL survive. No automatically applied purge or live customer deletion is authorized by this change.

#### Scenario: Retirement is interrupted
- **WHEN** an approved disposable retirement resumes after credentials are revoked but before all scoped resources are retired
- **THEN** it continues from observed evidence without affecting other purchases, retains approved holds and commercial history, and denies stale activation or recreation requests.
