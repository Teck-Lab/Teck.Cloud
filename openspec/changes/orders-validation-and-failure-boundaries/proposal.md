# Proposal

## Why

Orders now preserves the purchased product family in v1. The next step is to make validation and failure handling consistent without changing what buyers and staff see. HTTP-specific validators currently own some rules that also apply to direct and broker calls; Orders also classifies framework and dependency failures by path and exception type.

## What Changes

- Use Wolverine FluentValidation for deterministic input rules wherever an Orders command, query or broker consumer is dispatched. Preserve authorization before tenant data access, state-dependent decisions and database constraints. Keep binding and response mapping in FastEndpoints and gRPC adapters.
- Standardize failure translation in SharedKernel Infrastructure and adopt it in Orders. Keep service-owned public errors, broker retry/dead-letter behavior and diagnostic boundaries explicit.
- Build one validated Orders catalog at startup after configuration preparation. Keep product family and price as validated values and evaluate staff representation in Application without changing purchase eligibility, v1 payloads, persisted facts, legacy provenance or replay.
- Adopt generated DI registrations for suitable services in the production Orders host and its service template, preserving lifetimes, scoped tenant/context ownership and explicit special registrations.
- Update the existing architecture rules, templates and guidance. Use structural tests only where supported, runtime tests for pipeline behavior and independent review for semantic boundaries. No new enforcement tool or repository-wide migration.

## Capabilities

### New Capabilities

- `orders-validation-and-failure-contracts`: Consistent rejection and transport-specific delivery outcomes for Orders inputs and the shared validation foundation.

### Modified Capabilities

- `commerce-product-identity`: Explicit validated offer configuration and staff response compatibility without changing product-family, eligibility, price or purchase-history semantics.

## Impact

Teck.Cloud only for product code: SharedKernel Infrastructure, Orders layers and test fixtures, existing .NET templates and their verification. Licensing and other existing foundation consumers get compatibility checks, not a rewrite or a contract change. Configuration owners prepare every deployed Orders catalog before the stricter binary is eligible for rollout. No schema, API/protobuf/event version, Stripe, UI, workflow or deployment rollout changes are part of this plan. Fulfills the authorized architecture follow-up to the shipped feature in Teck.Cloud #186; the closed feature and its archive remain history.
