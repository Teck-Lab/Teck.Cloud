## 0. Landed prerequisites (historical)

- [x] 0.1 Commerce v1 contract (#28, `32e6421d7595582600ceaa9411bc26454ee966d3`) and private-v2 addendum (#34, `db89b19549ff48f1c116c1a8dd8f8c5e6869ddab`). TECCL-33's historical repair is Done; it does not prove a new scan.

## 1. TECCL-35 - Dependency and CI sync (Maintenance / Infrastructure / M / High)

- [ ] 1.1 Anders (senior helper for workflow/dependency coupling), with the security owner and Columbo, projects C from actual integration and current main using the exact path rules in design. Keep #46/#57 historical. Run locked restore, audit, policy, composed Keycloak build and native history proof S1/S2.
- [ ] 1.2 After Hopper and Curie clear this package and Columbo dispatches, deliver one reviewed successor or independently verified no-op. Compare hosted and signed landed trees, and release only TECCL-36 at L. Upstream issues #44/#56 stay closed.
- [ ] 1.3 Anders (senior helper for CI/runtime coupling) addresses P2 only on existing #72 after both plan gates. Add the producer sidecar, two opt-in consumers and assertions on actual running images, preserve local builds, run P2a-P2e, and bind passing native evidence to the exact amended head before signed landing L. Require proof of the named test and matching Docker engine image ID in each required compiled static pass and each selected Keycloak-bearing Aspire project; lane-wide success is insufficient.

## 2. TECCL-36 - Config and projected integration (Maintenance / Infrastructure / S / Medium)

- [ ] 2.1 Lovelace (bounded implementation helper) starts after L. Copy only current reviewed main's `openspec/config.yaml` or record equal bytes. Require exact native and signed K proof S3.
- [ ] 2.2 Verify a clean complete P39 on the real current draft #39 checkout with both gates. Columbo verifies M/K and the matching run again before backend release.

## 3. TECCL-12 - Backend Stage 2A (Feature / Commerce / XL / Critical)

- [ ] 3.1 Anders (senior helper for tenant/payment/licensing boundaries; independent security specialist) resumes existing #42 to integration only after L/K/M2 and dispatch. Preserve YARP HTTP and Orders auth, private v2 gRPC, v1 JSON, MemoryPack default and Redis invalidation. Run B command and B2-B5, including the named B4 private Scalar service/version and non-public-listener proof, before signed landing; require native exact-head proof and review. Public issue [#24](https://github.com/Teck-Lab/Teck.Cloud/issues/24).

## 4. TECCL-13 - Web Stage 2B (Feature / Web / L / High)

- [ ] 4.1 Hakon (scoped frontend helper for fixture tests; senior for auth/build overlap) may start and publish reviewed exact-head #29 conflict/base-only maintenance after separate signoff and dispatch, independent of #39. If effective CI no longer scans that image, no vendor pin or exception; if an applicable native gate remains, keep it and require verified supported vendor input plus exact scoped repair approval. Use W1 and no merge on this exception.
- [ ] 4.2 Gate normal product work and merge on fresh #39 Stage 2B proof. Keep #29 targeting main; both apps use the shared UI and their own auth DB/gateway. Run W1 and W4-W6 on the exact reconciled candidate before the reviewed main landing: shared tokens/Base UI plus separate native and packaged theme; live separate Keycloak app sessions and scoped REST paging without invented totals; offline partial/complete/error/approval/denial without fetch. Keep applicable image/coverage/security checks and require signed landing. Compose main into integration before Stage 3. Public issue [#22](https://github.com/Teck-Lab/Teck.Cloud/issues/22).

## 5. TECCL-14 - Assembled acceptance Stage 3 (Feature / Commerce / L / High)

- [ ] 5.1 Lovelace (senior helper for real browser auth/transport) starts after verified backend and web landings and sync. Add the missing isolated both-tier Application E2E scenario per design; use exact #39 with A1-A5, no fake gateway, production data or infrastructure changes. Hopper reviews the composed candidate; jl owns final integration merge. Public issue [#23](https://github.com/Teck-Lab/Teck.Cloud/issues/23).
