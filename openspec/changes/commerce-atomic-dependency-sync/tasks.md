## 0. Landed prerequisites (historical)

- [x] 0.1 Commerce v1 contract (#28, `32e6421d7595582600ceaa9411bc26454ee966d3`) and private-v2 addendum (#34, `db89b19549ff48f1c116c1a8dd8f8c5e6869ddab`). TECCL-33's historical repair is Done; it does not prove a new scan.

## 1. TECCL-35 - Dependency and CI sync (Maintenance / Infrastructure / M / High)

Use existing PR #72. Preserve the 63-file sync at `ca95ad50` with only the exact planning-history fingerprint described in the design. Keep the existing CI behavior. Investigate any inherited image reuse concerns separately only if authorized.

- [ ] 1.1 Anders (senior helper for workflow/dependency coupling), with the security owner and Columbo, projects C from actual integration and current main using the exact path rules in design. Keep #46/#57 historical. Run locked restore, audit, policy, composed Keycloak build and native history proof S1/S2.
- [ ] 1.2 After Hopper and Curie clear this package and Columbo dispatches, deliver one reviewed successor or independently verified no-op. Compare hosted and landed trees, and release only TECCL-36 at L. Upstream issues #44/#56 stay closed.

## 2. TECCL-36 - Config and history-ledger order reconciliation (Maintenance / Infrastructure / S / High)

Historical sync and backend-entry evidence only. Task 2.2 did not become a prerequisite for retargeted #29.

- [ ] 2.1 Lovelace (senior helper for scan-coverage parity) starts from verified L; construct only the exact main config and order-only existing ledger described in design. Security owner checks private entry/comment parity, unchanged scanner inputs and exact full projection. Bind Hopper review and native checks to exact candidate and verify guarded squash K matches the tested tree.
- [ ] 2.2 Columbo verifies fresh hosted #39 M2 at [M,K] against exact P39, both current required aggregates and applicable job evidence, then rechecks live pins and the frozen #42 before downstream release.

## 3. TECCL-12 - Backend Stage 2A (Feature / Commerce / XL / Critical)

Historical Stage 2A entry gate; #42 has landed on integration. Do not replay L/K/M2 to start Stage 2B.

- [ ] 3.1 Anders (senior helper for tenant/payment/licensing boundaries; independent security specialist) resumes existing #42 to integration only after L/K/M2 and dispatch. Preserve YARP HTTP and Orders auth, private v2 gRPC, v1 JSON, MemoryPack default and Redis invalidation. Run B command and B2-B5, including the named B4 private Scalar service/version and non-public-listener proof, before the integration merge; require native exact-head proof and review. Public issue [#24](https://github.com/Teck-Lab/Teck.Cloud/issues/24).

## 4. TECCL-13 - Web Stage 2B (Feature / Web / L / High)

- [ ] 4.1 After Hopper Plan Review and Curie Plan Approval of the same retarget revision, Columbo dispatches Hakon once as sole child author and publisher. Reconcile current `integration/teccl-10-commerce` into the preserved #29 resolution without dropping ancestry, using the assigned managed checkout and the publication guards in design. Neither an assembled #39 run nor a new backend-only #39 preflight gates this maintenance. No new transport, scanner exemption, product change or merge in this task.
- [ ] 4.2 Before authorized #29 squash to integration, require Hopper review of the revised remote head, W1 and W4-W6 including candidate-bound live W5, and applicable #29 native CI with `Affected checks` and `Security and quality gate` on its exact retargeted candidate. Preserve all selected image, coverage and security checks. Verify the integration landing matches that tested tree. Public issue [#22](https://github.com/Teck-Lab/Teck.Cloud/issues/22). A red #39 does not itself block #29; a failing required #29 preflight or CI check does block the corresponding operation.

## 5. TECCL-14 - Assembled acceptance Stage 3 (Feature / Commerce / L / High)

The fixture implementation in 5.1 landed through #93 at `9cd3aedca247013f6852135adabc9f9158f32262`. The steps are retained as the accepted brief and proof requirements; do not repeat implementation, dispatch or merge. Only composed #39 acceptance is pending.

- [ ] 5.1 Lovelace (sole Stage 3 author; senior helper for cross-service fixture and CI binding) adds one two-case TypeScript Playwright regression at `tests/e2e/web/Commerce.E2ETests` via Nx/Bun and the test-only Aspire AppHost/lifecycle helper in `tests/fixtures` described in A1/A4. Columbo dispatches after Hopper Plan Review and Curie Plan Approval of this revision and verified #42/#29 landings plus TECCL-30/33 evidence. Preparation uses the landed integration checkout; publication follows the existing approved branch route with default preflight on the exact write destination. Clean composed #39 is required for acceptance, not preparation. Keep real auth/persistence and both-tier A1-A5; no production data, new API contract, GitOps or child issue.
  - Prove graph and selection with `bun run nx show project Commerce.E2ETests --json` and `bun run nx show projects --affected --with-target=test:e2e --json` for actual affected app/fixture inputs; check the existing workflow's independent Chromium installs, preserving applicable Actionlint/Zizmor, selected lanes and full coverage policy. Run `CI=true NX_DAEMON=false bun run nx run Commerce.E2ETests:test:e2e --skipNxCache` in the pinned, Docker-backed checkout. Show trusted HTTPS discovery for both exact issuers, HTTP/1.1 Orders and HTTP/2 Licensing readiness after initialization, fresh native Admin MFA and a committed decision through normal ingress, and both named cases with separate tenant/provider/placement records and Storefront bound to the fixture HTTPS checkout origin. Withhold the fixture CA for the existing failed-setup check; show the backend is not ready and the owned stack cleans up within its deadline. This target is new, not an existing test pass.
  - On clean composed [#39](https://github.com/Teck-Lab/Teck.Cloud/pull/39), require complete same-attempt Application E2E logs and sanitized `verification-aspire-<github.sha>` results proving trusted startup and both Commerce cases actually passed through normal admission; reject skipped, zero or partial results. Reuse matching lower-layer results for A2-A5 transport, lifecycle and compatibility. Hopper reviews the actual tested checkout and evidence; Columbo owns coordination of exact-head required checks and any inherited integration recovery. Only jl merges #39 to `main` after full A1-A5 and native gates. Public issue [#23](https://github.com/Teck-Lab/Teck.Cloud/issues/23).

## 6. Existing parent #39 - Ancestry publication only (Maintenance / Platform / S / High)

- [ ] 6.1 Coordination (Columbo) owns recovery; the assigned GitHub App MCP runtime owner enables the single ref-scoped operation in the design, using a senior helper because an incorrect ref write affects final release and workflow controls. Independently validate the operation's permitted repo/ref/PR, expected parents and tree, non-forcing update, installation identity and repository permissions (P1). This is a parent-owned prerequisite, not a new Commerce child or broader App/tool grant. If a capability or permission cannot be obtained, record the exact missing operation or grant and hold #39; no native/fallback write.
- [ ] 6.2 After Hopper and Curie approve the same revision and P1 is ready, Columbo rebinds H/M/T, verifies current rules and exact-destination coverage preflight, and invokes the App once: build and verify N, then compare-and-update only integration with GraphQL `beforeOid=H`, `afterOid=N`, `force=false` (P2). Verify remote head, tree, parents, activity actor, scope, clean mergeability and unchanged main target. Changed/ambiguous inputs stop publication until reconciled; do not replay a failed operation unchanged. No write to main and no merge in this task.
- [ ] 6.3 On repaired #39, Columbo collects fresh required CI and actual checkout binding; Lovelace owns sanitized same-attempt both-tier browser evidence, Anders and Hakon retain the lower-layer A1-A5 evidence responsibilities, and Hopper independently reviews the exact composed candidate (P3). Hold Draft and TECCL-14/#23 open until the gates pass. Keep the existing final PR and project lead's exclusive final squash authority.
