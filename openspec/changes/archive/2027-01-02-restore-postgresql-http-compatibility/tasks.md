# Tasks

## 1. Restore the dedicated HTTP verifier

Single standalone deliverable (S, Medium; Bug, Platform). Hamilton owns implementation following independent Plan Review. No child issues, stages, unresolved contract decisions, or external dependencies. Teck.Cloud #203 is the acceptance record. Keep the candidate OpenAPI, shared Commerce/Buf commands, baseline resolution, CI job policies and production code outside the change.

- [x] 1.1 Change the dedicated target in `contracts/dedicated-postgresql/http/project.json` and add its narrowly scoped comparison entry point in the same project. Keep the native path equivalent to `package.json`'s `contracts:diff:http`. On the exact broken Git blob, prove the pinned CLI compares the historical schemas after only the two example definitions are restored; preserve its warning threshold and reference restrictions.
- [x] 1.2 Extend `tools/contract-breaking.test.mjs` and its `nx.json` tooling inputs for the dedicated entry point and comparison/test inputs. Run `node --test tools/contract-breaking.test.mjs` with the exact historical bytes seeded in a disposable Git repository, including from shallow checkouts. Cover compatible, breaking, warning-threshold, reference-policy and malformed-input cases from `design.md`, and keep the existing empty-tree, bad-history and transport assertions. Use the existing `nx show projects --affected --with-target=... --json --files=...` test pattern to prove an adapter-only change selects the dedicated contract target and `check-contract-breaking:test:tooling`.
- [x] 1.3 Run the focused Nx target and affected selection against each real base/head pair in `design.md`, and capture the hashes and output. Run `bun run check` and applicable pre-publication checks per `docs/delivery/ci.md`; preserve normal affected and security CI. Do not introduce a workflow or dependency change for this repair.

## Workflow follow-up

- Publish one standalone PR into `main` through the GitHub App. Coordination owns eligible queue submission after independent exact-head review and required CI; there is no integration branch or child PR. Validate and archive this tooling-only change in the delivery revision per repository policy once its implementation tasks are proven.
- Coordination records required recovery evidence from the ordinary post-merge `main` push at the landed SHA as described in `design.md`, separately from the PR and merge-group checks. Native PR auto-completion remains enabled.
