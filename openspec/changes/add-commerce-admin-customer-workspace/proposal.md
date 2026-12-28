# Commerce Admin customer workspace and order work queue

## Why

Staff currently need a tenant UUID or a configured tenant before they can find an order, and cannot see which authorized customers' orders need attention across tenants. Give staff a way to find the customer and understand why an order needs attention without replacing the order-detail workflow.

## What Changes

- Add an explicitly authorized staff search by customer organization name or exact order ID. Both lead to a workspace with the organization's canonical name and recent orders, including activation information where recorded.
- Add a bounded work queue with status and order-age filters. Distinguish awaiting approval, paid but not ready, and terminal activation failure; open the existing order detail for action.
- Enforce staff tenant scope on discovery, workspace and direct links without granting new mutation rights or changing action audit attribution.
- Keep payment overrides, forced readiness, impersonation, a second organization registry, and new subscription-management workflows out of scope. Use canonical product-family labels only if and when the contract from [#153](https://github.com/Teck-Lab/Teck.Cloud/issues/153) is available; it does not block this work.

## Capabilities

### New Capabilities

- `commerce-admin-customer-workspace`: authorized customer lookup and workspace, actionable-order triage, and tenant-safe drill-down into existing actions.

### Modified Capabilities

None.

## Impact

Stage 1's Admin v1 candidate was accepted and merged in #155. This replan covers only Stage 2 and assembled acceptance after #171. The grant relation is additive Orders business schema; shared Wolverine storage ownership and Licensing behavior do not change.

Teck.Cloud only: Commerce Admin v1 contracts, Admin Gateway, Orders read and staff authorization paths, Admin UI, and their tests. Keycloak remains the organization authority; Orders owns order facts and the company does not need a data backfill or a new identity registry. The contract, implementation, and assembled verification are staged in [tasks.md](tasks.md). Product outcome: [Teck-Lab/Teck.Cloud#154](https://github.com/Teck-Lab/Teck.Cloud/issues/154).
