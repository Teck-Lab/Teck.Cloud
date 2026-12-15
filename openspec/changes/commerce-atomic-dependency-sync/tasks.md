## 0. Landed prerequisites (historical)

- [x] 0.1 Commerce v1 contract (#28, `32e6421d7595582600ceaa9411bc26454ee966d3`) and private-v2 addendum (#34, `db89b19549ff48f1c116c1a8dd8f8c5e6869ddab`). TECCL-33's historical repair is Done; it does not prove a new scan.

## 1. TECCL-35 - Dependency and CI sync (Maintenance / Infrastructure / M / High)

Use existing PR #72. Preserve the 63-file sync at `ca95ad50` with only the exact planning-history fingerprint described in the design. Keep the existing CI behavior. Investigate any inherited image reuse concerns separately only if authorized.

- [ ] 1.1 Anders (senior helper for workflow/dependency coupling), with the security owner and Columbo, projects C from actual integration and current main using the exact path rules in design. Keep #46/#57 historical. Run locked restore, audit, policy, composed Keycloak build and native history proof S1/S2.
- [ ] 1.2 After Hopper and Curie clear this package and Columbo dispatches, deliver one reviewed successor or independently verified no-op. Compare hosted and landed trees, and release only TECCL-36 at L. Upstream issues #44/#56 stay closed.

## 2. TECCL-36 - Config and history-ledger order reconciliation (Maintenance / Infrastructure / S / High)

- [ ] 2.1 Lovelace (senior helper for scan-coverage parity) starts from verified L; construct only the exact main config and order-only existing ledger described in design. Security owner checks private entry/comment parity, unchanged scanner inputs and exact full projection. Bind Hopper review and native checks to exact candidate and verify guarded squash K matches the tested tree.
- [ ] 2.2 Columbo verifies fresh hosted #39 M2 at [M,K] against exact P39, both current required aggregates and applicable job evidence, then rechecks live pins and the frozen #42 before downstream release.

## 3. TECCL-12 - Backend Stage 2A (Feature / Commerce / XL / Critical)

- [ ] 3.1 Anders (senior helper for tenant/payment/licensing boundaries; independent security specialist) resumes existing #42 to integration only after L/K/M2 and dispatch. Preserve YARP HTTP and Orders auth, private v2 gRPC, v1 JSON, MemoryPack default and Redis invalidation. Run B command and B2-B5, including the named B4 private Scalar service/version and non-public-listener proof, before the integration merge; require native exact-head proof and review. Public issue [#24](https://github.com/Teck-Lab/Teck.Cloud/issues/24).

## 4. TECCL-13 - Web Stage 2B (Feature / Web / L / High)

- [ ] 4.1 Hakon (scoped frontend helper for fixture tests; senior for auth/build overlap) reconciles the existing #29 head with `integration/teccl-10-commerce` under the approved maintenance scope. Preserve the local resolution and publish the child through managed Git after preflight. If effective CI no longer scans that image, no vendor pin or exception; if an applicable native gate remains, keep it and require verified supported vendor input plus exact scoped repair approval. Use W1 and no merge on this exception.
- [ ] 4.2 Gate normal product work and merge on fresh #39 Stage 2B proof. Keep #29 targeting `integration/teccl-10-commerce`; both apps use the shared UI and their own auth DB/gateway. Run W1 and W4-W6 on the exact reconciled candidate before the reviewed integration landing: shared tokens/Base UI plus separate native and packaged theme; live separate Keycloak app sessions and scoped REST paging without invented totals; offline partial/complete/error/approval/denial without fetch. Keep applicable image/coverage/security checks and verify the landing SHA. Verify #42 and #29 on the assembled #39 head before Stage 3. Public issue [#22](https://github.com/Teck-Lab/Teck.Cloud/issues/22).

## 5. TECCL-14 - Assembled acceptance Stage 3 (Feature / Commerce / L / High)

- [ ] 5.1 Lovelace (senior helper for real browser auth/transport) starts after verifying both backend and web landings on `integration/teccl-10-commerce`. Add the missing isolated both-tier Application E2E scenario per design; use exact #39 with A1-A5, no fake gateway, production data or infrastructure changes. Hopper reviews the composed candidate; jl owns final integration merge. Public issue [#23](https://github.com/Teck-Lab/Teck.Cloud/issues/23).
