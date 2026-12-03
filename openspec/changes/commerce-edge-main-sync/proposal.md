# Commerce edge contract and upstream sync

## Why

Make the Commerce addendum reviewable against the current base and OpenSpec guidance without losing the reviewed contract fixes or changing the published Commerce wire. Preserve the existing both-tier purchase and licensing acceptance.

## What Changes

- Record the published v1 compatibility, authenticated edge, private catalogue, and private v2 service behavior in one capability spec. No breaking public wire change.
- Treat the upstream squash checked before and after the write under existing GitHub protections and exact-head renewal as an operational checkpoint, not a product requirement, with its own separately linked PR, independent review, Delivery and landed readback. Verify that the landed integration tree equals the tested tree without claiming that the squash preserves main ancestry. The existing contract PR keeps its target and contract diff. Landed-tree readback detects observable mismatches; it does not prevent the base from changing.
- Run the history-scan repair and the upstream sync as two independent operational checkpoints, with the repair covering verified test-fixture and document-integrity checksum false positives only; each completes its own review and Delivery before the contract refresh. Product requirements are unchanged.
- Keep PR #34 contract-only. Any remediation that would change its approved diff pauses delivery and requires a newly reviewed plan and exact-candidate evidence. The existing history scan and security gate must pass on the delivered candidate.
- Verify a separately reviewed history-scan repair covering verified test-fixture and document-integrity checksum false positives only, on integration before the upstream sync and the contract head refresh, as its own separately linked operational PR with independent review, Delivery and landed readback. Keep the scanner and exact-candidate checks enabled; the contract PR carries none of the repair diff.
- Keep independent contract review, applicable CI, and repository-owner security triage distinct. No scanner configuration change, deployment, or data migration.
- Require actual same-attempt sanitized Application E2E job logs for assembled acceptance, not independent archive downloads or samples.

## Capabilities

### New Capabilities

- `commerce-edge-contract`: Records the existing Commerce v1 wire compatibility and authority, versioned non-production catalogue behavior, and private v2 service routing. This is a new OpenSpec record, not a new product capability.

### Modified Capabilities

- None. The repository has no existing OpenSpec capability for this contract.

## Impact

Teck.Cloud only. Coordination owns synchronization and candidate provenance; the contract provider, read-only consumer, and independent reviewer renew exact-head evidence. Backend and Web acceptance retain their existing owners and stage dependencies. The Stage 3 owner supplies actual Application E2E run and job links for the child, landed integration and final parent candidates; independent review and delivery verify each job's sanitized evidence through GitHub MCP. Public acceptance criteria are unchanged.
