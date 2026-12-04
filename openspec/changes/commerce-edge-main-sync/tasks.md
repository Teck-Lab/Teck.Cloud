# Commerce Edge Main Sync Tasks

## 0. Historical repair checkpoint R (completed)

- [x] R.1 [PR #36](https://github.com/Teck-Lab/Teck.Cloud/pull/36) merged into integration as the separate one-file repair. Only the existing root `.gitleaksignore` changed from B0 to BR; scanner policy and #34's contract diff were unchanged.
- [x] R.2 Independent review and passing CI were recorded for head `f9d45141173ed1e8e42f6c5666e46677fe4dc826`, B0 `41d0da5d31635acd58d72a676297c18232facd81`, and tested merge `f3e773859175a0d586fb697a31d3e65ef2b1994a`. Delivery verified the full tested tree equaled landed BR `87dfda8e321381cfb4c5694afe9a8cccae423581` and the B0-to-BR delta was repair-only.

## 1. Historical upstream sync checkpoint S1 (completed)

- [x] 1.1 [PR #38](https://github.com/Teck-Lab/Teck.Cloud/pull/38) separately applied the approved B0-to-M0 overlay on BR `87dfda8e321381cfb4c5694afe9a8cccae423581`: only `AGENTS.md`, `docs/agent-instructions.md`, and `openspec/config.yaml` changed, with the repair retained.
- [x] 1.2 Independent review and passing CI were recorded for M0 `83fed367d981fad2249fde72ea79119f9f77d5dc`, base BR, and tested merge `be41590c02240bc3c7b8e782fe59c925533b4551`. Delivery verified the full tested tree equaled landed B1 `01e03eaca7ae45c5404a31054ef584a355c84b5d` and matched the expected overlay. Parent metadata is checked where exposed; tree equality alone is not evidence of ancestry.

Reconcile missing or contradictory checkpoint evidence read-only; stop advancement and do not replay R or S1.

## 2. Renew proof on the existing contract candidate

- [x] 2.1 Historical: verified separate R/S1 landings and the one native #34 refresh at H1 `ccbd979606fdeffc1374f99cd9d4403d49483d27`, B1 `01e03eaca7ae45c5404a31054ef584a355c84b5d`, and T1 `d3ed87adfdcc901826612418d458a22e86322ce6`. Complete H1/T1 trees matched with the original ten-path delta and repair/upstream entries intact. This is not current CI proof; do not replay.
- [x] 2.2 Historical: one C2-to-D0 correction completed for F1-F4 and T1-T2. Independent implementation review rejected Delivery at D0 `eac3cde7bb0a2e3cb91000c00255e978d0c55ad5`, B1 `01e03eaca7ae45c5404a31054ef584a355c84b5d`, and U0 `1dc879ea9555fadad0eb4e3d6076e84fa4d0663d`; no replay or carryover approval.
- [x] 2.3 Historical: the single four-blob D0-to-E correction for F5-F8 was published. The E `6297f190cdb3e251e7cc858e8f65f0ebf9d8c4be` / B1 `01e03eaca7ae45c5404a31054ef584a355c84b5d` / V `b7671e8ba0eba3e724e608ceb9f79a7854cb7f18` independent review rejected Delivery. No replay or carryover approval.
- [ ] 2.4 After exact-package approvals, publish the F9/F10 correction as one E-to-N prose commit on the existing PR #34 source. Only `docs/contracts/commerce/v1/edge-and-service-http.md` changes, in §§7.2 and 7.3. Recheck E/B1/V, then verify the one-blob diff, preserved B1-to-N roster, `Tree(N) == Tree(W)` and parents when exposed. Require fresh N checks and both independent N/B1/W evidence records.
- [ ] 2.5 Independently review exact N/B1/W when both complete records match, without waiting for hosted CI. In Delivery require current applicable CI at actual checkout, including the history scan and security gate, protected expected-head squash and landed readback. A moved tuple returns to Plan; head-only evidence cannot advance and no second source write is authorized.

## 3. Retain the product delivery evidence

- [ ] 3.1 Run the Stage 2A backend matrix (B1-B5, applicable C1-C5) on the replacement candidate, including durable restart, tenant denials, same-origin trust rotation with retired-refresh fencing, confined reference handling through the actual staff render surface, and cross-instance Redis.
- [ ] 3.2 Hakon runs Stage 2B builds and exact-head Web tests (W1-W6, applicable C2 and C4), including separate sessions, scoped paging, checkout recovery and offline UI behavior.
- [ ] 3.3 Verify the real Commerce E2E target and validated selection. For E1-E4 and integrated C1-C5 require three distinct PR-event candidates: the Stage 3 child tested merge tree, the parent synchronize attempt matching the landed integration tree, and the final parent candidate after the last main refresh or ref change. For each, the owner supplies actual checkout and job provenance plus the single validated `COMMERCE_E2E_EVIDENCE` record; independent review and delivery read the same-attempt sanitized job log through GitHub MCP and verify both-tier, negative, transport, Redis and v1 proof. Keep D1-D3 historical. Lovelace adds the current-invocation typed primary Redis Sentinel and broker MIME producers, correlates both routes to both positive cases, and validates primary/probe inputs separately. Read ordered parents from the actual checked-out commit and validate `[B,H]` and tested tree for each of the three named attempts; add only `orderedParents` to the bounded evidence envelope. Run `node --test tools/commerce-e2e-ci.test.mjs` on the Stage 3 candidate to reject missing/extra or stale runtime input, runtime data in the probe, non-Sentinel readiness, missing/duplicate/uncorrelated or wrong-MIME deliveries, stale selection, wrong ref/SHA/attempt, one or reordered parents, and final HEAD/tree drift. Require no positive proof or broad upload on the affected failure path. Retain marker-absence and mixed Identity checks.
