# Commerce edge contract and upstream sync

## Why

Make the Commerce addendum reviewable against the current base and OpenSpec guidance without losing the reviewed contract fixes or changing the published Commerce wire. Preserve the existing both-tier purchase and licensing acceptance.

## What Changes

- Record the published v1 compatibility, authenticated edge, private catalogue, and private v2 service behavior in one capability spec. No breaking public wire change.
- The history-scan repair ([PR #36](https://github.com/Teck-Lab/Teck.Cloud/pull/36), BR `87dfda8e321381cfb4c5694afe9a8cccae423581`) and the upstream sync ([PR #38](https://github.com/Teck-Lab/Teck.Cloud/pull/38), B1 `01e03eaca7ae45c5404a31054ef584a355c84b5d`) are completed operational checkpoints, not product requirements. Each had separate review, Delivery and tested-to-landed tree readback. The upstream sync was a content-only squash, not proof of main ancestry. Reconcile those records read-only; missing or contradictory evidence stops advancement and never authorizes replay. PR #34 retains its target and contract-only boundaries.
- Keep PR #34 contract-only. Any remediation that would change its approved diff pauses delivery and requires a newly reviewed plan and exact-candidate evidence. The existing history scan and security gate must pass on the delivered candidate.
- Reconcile staff admission and service-owned tenant resolution, disambiguate private license binding echoes, and separate static syntax, shape and forwarding guard proofs. Preserve existing wire artifacts and keep runtime privacy proof with the owning service integration.
- Keep independent contract review, applicable CI, and repository-owner security triage distinct. No scanner configuration change, deployment, or data migration.
- Require actual same-attempt sanitized Application E2E job logs for assembled acceptance, not independent archive downloads or samples.

## Capabilities

### New Capabilities

- `commerce-edge-contract`: Records the existing Commerce v1 wire compatibility and authority, versioned non-production catalogue behavior, and private v2 service routing. This is a new OpenSpec record, not a new product capability.

### Modified Capabilities

- None. The repository has no existing OpenSpec capability for this contract.

## Impact

Teck.Cloud only. Coordination owns synchronization and candidate provenance; the contract provider, read-only consumer, and independent reviewer renew exact-head evidence. Backend and Web acceptance retain their existing owners and stage dependencies. The Stage 3 owner supplies actual Application E2E run and job links for the child, landed integration and final parent candidates; independent review and delivery verify each job's sanitized evidence through GitHub MCP. Public acceptance criteria are unchanged.
