# Commerce edge contract and upstream sync

## Why

Make the Commerce addendum reviewable against the current base and OpenSpec guidance without losing the reviewed contract fixes or changing the published Commerce wire. Preserve the existing both-tier purchase and licensing acceptance.

## What Changes

- Record the published v1 compatibility, authenticated edge, private catalogue, and private v2 service behavior in one capability spec. No breaking public wire change.
- Treat the ancestry-preserving upstream sync and exact-head renewal as operational checkpoints, not product requirements. The existing contract PR keeps its target and contract diff.
- Keep independent contract review, applicable CI, and repository-owner security triage distinct. No scanner configuration change, deployment, or data migration.

## Capabilities

### New Capabilities

- `commerce-edge-contract`: Records the existing Commerce v1 wire compatibility and authority, versioned non-production catalogue behavior, and private v2 service routing. This is a new OpenSpec record, not a new product capability.

### Modified Capabilities

- None. The repository has no existing OpenSpec capability for this contract.

## Impact

Teck.Cloud only. Coordination owns the upstream synchronization and candidate provenance; the contract provider, read-only consumer, and independent reviewer renew exact-head evidence. The backend owns runtime catalogue, authorization, replay, and cache proof; Web and assembled acceptance retain their existing owners and stage dependencies. The design maps public acceptance to exact evidence surfaces and records repository-owner access and transport proof gates.
