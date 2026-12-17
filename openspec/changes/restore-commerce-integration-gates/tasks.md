# Tasks

One standalone delivery, no children: **Bug / Commerce / S / Medium**. After independent Plan Review and Plan Approval, Coordination assigns one implementation owner (`implementer`, Sol high) for the aggregate test, exact dependency transfer, and combined PR. Test and sync preparation have no sibling dependency; publication requires both on one candidate and a valid receipt. Landing requires exact-head review and native checks. No independent sync delivery or work on PR #77.

## 1. Prepare and verify the combined candidate

- [ ] 1.1 Recheck `integration/teccl-10-commerce` in a managed checkout. Use `git ls-tree <revision> -- package.json bun.lock` to compare live preimages and the main landing with the full blob IDs in design. Compare workspace manifests and relevant aggregate/test and CI inputs if the base has advanced; use the documented plan-review stop conditions for drift. Verify there is no competing open sync PR.
- [ ] 1.2 Add `RepeatedExpiredCheckoutRefreshIsNoOp` in `tests/integration/Commerce.IntegrationTests/Tests/OrderOutcomeIdempotencyTests.cs`. Prove the existing expired refresh clears stale payable values and the later identical replay preserves binding and revision/timestamp. Run the exact filtered .NET command in design: one pass, no skips.
- [ ] 1.3 Carry the exact `package.json` and `bun.lock` blobs from the main landing, without regenerating or copying other paths. Run pinned `bun install --frozen-lockfile` and both resolution assertions in design. Confirm unchanged copied bytes and no other dependency delta.
- [ ] 1.4 With both blobs and the Fact in place, run default managed coverage preflight for `integration/teccl-54-commerce-coverage-repair`. Reserve space and time for a cold run: the root input changes invalidate pre-patch report fingerprints and change the Keycloak source fingerprint. Use the existing local image build and browser prerequisites in design; do not assume a cached report or remote candidate image. Keep the receipt and full merged summary; include necessary upward baseline adjustments and verify the final inputs.

## 2. Review and land the single integration PR

- [ ] 2.1 Publish only the validated implementation paths via GitHub App MCP to the named delivery head and open one PR into Commerce integration, citing both issues with `Refs`. Verify remote head, base, contents, Multica association and native CI jobs. Hopper reviews the exact head; Coordination collects the actual CI checkout/tree and passing coverage, locked audit, and both aggregate gates per design.
- [ ] 2.2 Before authorized squash, recheck head/base/rules against the reviewed and tested candidate. Record the verified integration landing SHA and tree, exact blobs and matching coverage/security evidence. Reuse matching native results; preserve gates if inputs changed. Coordination hands verified landing evidence back to the dependency issue. Do not edit or retarget PR #77 or treat the integration landing as its acceptance.
