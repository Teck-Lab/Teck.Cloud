# Proposal

## Why

Teck.Cloud records shared and dedicated purchases, but dedicated allocation remains manual. Customers and operators need progress and recoverable operations, and services need to release without depending on the Provisioning API or queue.

## What Changes

- Preserve existing purchases, prices, ownership and history. For each new automated dedicated purchase, provision a separate CloudNativePG cluster with the required service databases; continue to isolate shared tenants and keep platform databases fixed.
- Activate only after verified readiness and commercial eligibility. Expose authorized customer progress and audited operator actions. Make retries reconcile existing resources instead of duplicating them.
- Replace Commerce Admin's per-organization Orders query fan-out with an authorized reporting path. Preserve scoped detail and writes. Make active organizations browsable without mandatory name search.
- Reuse the service's migration entry point for provisioning, fleet releases and recovery. Independently validate the fleet before a progressive API rollout; deploy compatible workers independently.
- Reconcile paid capacity and protection, prove recovery from actual backups, and support isolated restore, tenant-only extraction, movement and retirement without losing commercial history.
- Deliver disposable evidence, diagnostics, runbooks, service examples and repository guidance. See the [verification matrix](design.md#verification-plan) for acceptance A-I and proof owners.

## Capabilities

### New Capabilities

- `managed-postgresql-placement`: purchase isolation, credentials, placement resolution and write fencing (A, C).
- `managed-postgresql-operations`: durable provisioning, progress, operator recovery and activation (A, D).
- `managed-postgresql-protection`: day-two capacity, paid backup policy, restore, move and retirement (G).
- `service-fleet-delivery`: independent migration and safe API/worker rollout (E, F).

### Modified Capabilities

- `commerce-admin-customer-workspace`: active-organization browsing and database-backed reporting without widening individual access (B).
- `commerce-migrations`: apply the existing EF and Wolverine migration contract by service and target, independently of API/worker startup (E).

## Impact

- [Teck.Cloud #201](https://github.com/Teck-Lab/Teck.Cloud/issues/201) is the external scope. Orders owns payment, approval and immutable commercial facts; Licensing owns entitlement; Provisioning owns desired and observed operational state; each consuming service owns its schema and data. Preserve separate customer/Admin gateways and private gRPC.
- Reconcile the landed [dedicated contract](../../../contracts/dedicated-postgresql/README.md) with one cluster per new dedicated purchase without repurposing either v1 kind. Contract consumers and providers must agree on any extension and version boundary before dependent implementation. Keep My Products, catalog/price history and billing/subscription ownership with their existing work.
- Teck.GitOps supplies the versioned platform interfaces and Teck.Terraform supplies storage, object-store and identity infrastructure. This change alters neither repository and authorizes no production deployment, launch, live data change or destructive customer operation.
- Operations and documentation (H) and verification (I) are explicit deliverables across the change. Commercial terms, recovery objectives and live lifecycle authority are not implied by disposable fixtures.
