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

The fixture implementation in 5.1 landed through #93 at `9cd3aedca247013f6852135adabc9f9158f32262`. The steps are retained as the accepted brief and proof requirements; do not repeat implementation, dispatch or merge. Only composed acceptance on the verified replacement PR is pending.

- [x] 5.1 Landed fixture implementation: Lovelace's two-case TypeScript Playwright regression at `tests/e2e/web/Commerce.E2ETests` and the test-only Aspire AppHost/lifecycle helper in `tests/fixtures` described in A1/A4. Preserve real auth/persistence and both-tier A1-A5; no production data, new API contract, GitOps or child issue. This marks the fixture landing only, not assembled acceptance.
  - Prove graph and selection with `bun run nx show project Commerce.E2ETests --json` and `bun run nx show projects --affected --with-target=test:e2e --json` for actual affected app/fixture inputs; check the existing workflow's independent Chromium installs, preserving applicable Actionlint/Zizmor, selected lanes and full coverage policy. Run `CI=true NX_DAEMON=false bun run nx run Commerce.E2ETests:test:e2e --skipNxCache` in the pinned, Docker-backed checkout. Show trusted HTTPS discovery for both exact issuers, HTTP/1.1 Orders and HTTP/2 Licensing readiness after initialization, fresh native Admin MFA and a committed decision through normal ingress, and both named cases with separate tenant/provider/placement records and Storefront bound to the fixture HTTPS checkout origin. Withhold the fixture CA for the existing failed-setup check; show the backend is not ready and the owned stack cleans up within its deadline. The target now exists through #93; its child result is not replacement-PR acceptance.
  - On the clean composed replacement PR, require complete same-attempt Application E2E logs and sanitized `verification-aspire-<github.sha>` results proving trusted startup and both Commerce cases actually passed through normal admission; reject skipped, zero or partial results. Reuse matching lower-layer results for A2-A5 transport, lifecycle and compatibility. Hopper reviews the actual tested checkout and evidence; Columbo owns coordination of exact-head required checks and any inherited integration recovery. Only jl merges the replacement to `main` after full A1-A5 and native gates. Public issue [#23](https://github.com/Teck-Lab/Teck.Cloud/issues/23).

## 6. Parent replacement publication (Maintenance / Platform / S / High)

- [ ] 6.1 Columbo owns this parent-only outcome. Rebind live H/M/T and existing #39, reproduce the M-to-T ordinary patch in the managed Git object store and confirm allowed manifest and App route. After approval, use the local preflight capacity decision in the design: keep the current checkout and shared caches, satisfy the workspace pre-run disk rules, and admit one unchanged exact-destination default preflight only if the remaining restore, build, coverage and fixture writes fit. Record the capacity basis and same-checkout receipt, or the exact stop reason; no unsupported cache reuse, repeat cleanup or unchanged retry (P1). Use a senior helper for candidate/CI binding; no Commerce child, runtime change or new delivery finding is authorized. Stop on moved pins or path, size, mode, permissions or receipt errors.
- [ ] 6.2 After Hopper and Curie approve the same amendment, Columbo alone uses App `create_branch` from `main` and sequential `push_files` on `integration/teccl-10-commerce-release`; enforce per-batch head/manifest checks and final full T equality. Keep #39 draft while authoring; close it unmerged only after branch verification, then open a single replacement draft into `main` with `Fixes #21` and `Refs #23`. Verify both Multica links and GitHub closing contract; preserve the old branch and follow the documented recovery if draft creation fails (P2).
- [ ] 6.3 Collect new exact-head required CI and actual checkout binding on the replacement. Lovelace owns both same-attempt browser cases; Anders and Hakon retain lower-layer A1-A5 evidence responsibilities. Hopper independently reviews the composed candidate (P3). Keep the replacement draft and TECCL-14/#23 open until gates pass. Only the project lead may perform the final squash.
