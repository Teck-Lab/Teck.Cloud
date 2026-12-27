# Tasks

> The root `semver@7` override is present. The lockfile cannot establish the
> historical approval and two-branch verification sequence below. Keep that
> evidence open and do not replay publication to reconstruct it.

## 1. Patch and verify the default-branch candidate

- [ ] 1.1 Coordination verifies Hopper's Plan Review and Curie's Plan Approval for the same OpenSpec revision and checks Sprint 1 placement on Project #6. Dispatch the standalone Security / Infrastructure / S / Medium work to the tooling `implementer`. No children.
- [x] 1.2 On `integration/teccl-52-semver-audit-recovery`, add the root scoped override `"semver@7": "7.8.6"`, regenerate `bun.lock` with pinned Bun `1.4.1`, and run the frozen install and both resolution assertions in design.md. Record exact base/tree, inventory, and installed Nx resolution. Do not publish unexpected scope or graph changes.
- [ ] 1.3 Publish through GitHub App MCP and open `fix(deps): remediate locked semver audit failure (TECCL-52)` to `main`. Verify the Multica link, `Refs #78`, required attribution, and preserve the lead assignment. Hopper reviews the exact candidate. For criterion 1, capture successful `Affected checks`, `Security and quality gate`, the actual locked audit and tooling checks, and native CodeQL eligibility on the exact checkout. The lead signs off and squash-merges through GitHub with all gates current; Coordination verifies main landing SHA, blobs and normal push-main CI.

## 2. Carry only the main landing to Commerce integration

- [ ] 2.1 Coordination branches `integration/teccl-52-semver-commerce-sync` from the current `integration/teccl-10-commerce` ref after main lands. Transfer only the reviewed `package.json`/`bun.lock` delta from the landed main commit; use design.md conflict rules. Prove the frozen graph again and open `fix(deps): sync patched semver to Commerce integration (TECCL-52)` to the integration branch through GitHub App MCP with `Refs #78` and the main landing link. No Commerce edits.
- [ ] 2.2 For the integration portion of criterion 2, bind Hopper's review, locked audit and required gates to the sync candidate and current target. The lead squash-merges after both main push and sync PR gates pass. Verify the resulting integration SHA, tree and patched blobs; reuse sync PR results where the tested and landed tree/inputs match.

## 3. Prove the current Commerce repair candidate and finish delivery

- [ ] 3.1 Coordination verifies the patched Commerce tip and assembled PR #77 merge tree. Use qualifying native checks if already available; otherwise execute the single authorized close/reopen at the recorded head and unchanged base target as specified in design.md. Record the two native run URLs, checkout SHA/tree, both aggregate conclusions and successful actual locked dependency audit. Interim local proof never clears this gate. Do not change branches, PR content or merge #77.
- [ ] 3.2 With both landings and all required evidence recorded, close #78 as completed and use the native Delivery-to-Done route with auto-completion still off. Verify GitHub closure, the final Multica status and release of the existing dependency. Do not merge #77 or deploy.
