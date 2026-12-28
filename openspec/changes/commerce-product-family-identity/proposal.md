# Proposal

## Why

Commerce currently identifies PostgreSQL offers by checkout selection and deployment tier. Admin and future Storefront consumers need to identify the product family independently, and order history must stay meaningful after an offer changes or is retired.

## What Changes

- Classify the existing shared and dedicated PostgreSQL offers and the eligible read-replica add-on under one stable family, separate from offer identity, price and tier.
- Expose family identity additively in the Commerce v1 catalog and order views. Capture the purchased family on orders created by the updated checkout writer, and classify orders without a captured family only when the historical facts establish it.
- Give staff a read-only Admin Offers view for a selected tenant and show the family on the Admin order list and detail. Storefront receives the contract but does not change its interface or checkout.
- Keep existing prices, add-on eligibility, stored purchase facts, authorization boundaries and both checkout journeys unchanged. No publishing or editing UI, new product, mixed-product cart, licensing changes or deployment rollout.

## Capabilities

### New Capabilities

- `commerce-product-identity`: Product-family identity for catalog offers and durable, tenant-scoped orders; read-only staff discovery; unchanged PostgreSQL purchase behavior. This covers all four acceptance criteria in [Teck.Cloud #153](https://github.com/Teck-Lab/Teck.Cloud/issues/153).

### Modified Capabilities

- None.

## Impact

Teck.Cloud only. Orders owns classification and purchase history, the customer and Admin gateways carry the additive v1 contracts, and Admin and Storefront own their generated consumers. The v1 agreement is already complete in #157. This revision retains that agreement after sync PR #170, reconciles the existing Orders implementation PR #166 with the current migration and fixture rules, and keeps Admin and assembled verification in their existing stages. No provider, price-seed or rollout changes. Coordination owns implementation handoff and final integration after independent plan review.
