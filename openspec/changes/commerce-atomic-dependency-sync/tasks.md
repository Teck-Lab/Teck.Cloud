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

- [ ] 5.1 After verified #42 and #29 landings on `integration/teccl-10-commerce` and verified TECCL-30/33 evidence, Columbo releases Lovelace for Stage 3 on assembled #39. Add the approved isolated both-tier Application E2E scenario per design and prove A1-A5; use lower-level evidence where inputs match, no fake gateway, production data or infrastructure changes. Hopper reviews the composed candidate; require #39's own exact-current-head CI and actual checkout evidence before jl alone merges it to main. Public issue [#23](https://github.com/Teck-Lab/Teck.Cloud/issues/23).
