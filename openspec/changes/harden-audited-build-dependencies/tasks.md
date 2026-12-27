# Tasks

> [#45](https://github.com/Teck-Lab/Teck.Cloud/pull/45) records the dependency
> repair. The exact historical scanner report, approved exceptions and clean
> overlay reproduction remain unverified here. Do not reapply the ledger.

## 1. Review the exact planning revision

- [ ] 1.1 Publish only the validated planning files on the existing working branch. Verify the published SHA and rerun `openspec validate harden-audited-build-dependencies --strict` against its exact config and change bytes before independent Plan Review.
- [ ] 1.2 Obtain independent review and explicit project-lead approval of the same ledger-only change and commerce evidence supersession. Until then, no replay, fallback image build, implementation, or merge.

## 2. Verify retained inputs and prepare the isolated ledger delta

- [ ] 2.1 Verify the retained NuGet metadata and generated locks without republishing. Run normal/static locked proof on the exact candidate and check the architecture comparator and standalone fixture baseline bytes. Return to Plan if drift requires a maintenance lock change.
- [ ] 2.2 Independently reproduce the commerce overlay from the pinned source in two private clean checkouts, run native generation and all four audited forced locked restores, and read back a redacted manifest with source, package inventory, outcomes and hashes. The downstream owner checks the manifest by replay before intake.
- [ ] 2.3 Verify the retained Bun override and resolved lock graph and require the actual Bun audit step on the final candidate.
- [ ] 2.4 Verify retained Keycloak input bytes and composed proof; rerun only the bounded composed check if needed. No new diagnosis or input change. Require the non-skipped final Keycloak CI gate.
- [ ] 2.5 After both approvals, verify the pinned redacted report and exact case set. Append only the 19 reviewed false positives to the existing ledger; verify that no existing ledger or scanner bytes were changed.

## 3. Prove and deliver the composition

- [ ] 3.1 Verify the final PR head and base in both existing aggregate gates, including the actual `Scan Git history for secrets` step, Bun audit, non-skipped Keycloak gate, .NET policy and dependency review.
- [ ] 3.2 With exact-head independent review, qualifying CI, and repository protections confirmed, perform the guarded merge. Record the landed SHA, closure and approved NuGet-only downstream route. Do not write to the commerce PR.
