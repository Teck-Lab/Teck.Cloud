# Tasks

## 1. Capture exact-image vulnerability evidence

- [ ] 1.1 Stage 1: retain native blocking and run the real image on the exact evidence PR. Bind unfiltered JSON to checkout, image and immutable vulnerability and Java DB manifests, then verify both safe files and hashes by same-run artifact readback (A1). Record the exact evidence checkpoint even if native findings keep the PR red; this does not prove a landing.

## 2. Preserve native gating and authorize scoped exceptions

- [ ] 2.1 Stage 2: Run separately authorized non-production proof without requiring Stage 1 to land. For production integration only, require actual eligible Stage 1 landing with advisory proof and use then-current main; fresh Stage 2 checks with empty policy must not pass a remaining blocker. require the trusted gate prerequisite Done, deployed verifier and live authority readback, and the separately reviewed delivery wait criteria. Ship empty production policy. In the approved non-production environment, prove the production-equivalent image lane and required aggregate plus actual native permitted and denied protected merge attempts. Verify exact approval and fresh recovery; deny self-authorization, replay, restored policy, missing authority, expiry and revocation even after an initially green check (A2-A3).

## 3. Prove inherited base attribution

- [ ] 3.1 Stage 1: use the exact PR runner's candidate/base Docker saves and real scans on a frozen DB snapshot. Prove archive/report/inspect identity, the pinned vendor digest chain and exact RPM joins; exercise typed denials for valid-but-foreign inputs, absent or ambiguous RPM records, limit overruns and truncation. Compare blocking multisets with the native gate. If the target finding is absent, prove real RPM provenance and native parity, not authorization (A3). Record the exact evidence checkpoint even if native findings keep the PR red; this does not prove a landing.

## 4. Verify the assembled workflow and track vendor remediation

- [ ] 4.1 Before either merge, check exact-head advisory fixtures, the isolated workflow and unchanged required gates, and read back issue-level PR auto-completion opt-out. The evidence PR is non-closing (A4 pre-merge).
- [ ] 4.2 Read back independent advisory proof on each actual main-push landing SHA. No landing proof is due on a held PR; record the remaining blocker and route it without closing the feature (A4 post-merge).
- [ ] 4.3 Close the canonical issue only through the fully evidenced Stage 2 change, then complete Delivery after exact final landing evidence (A2-A4). A held PR or a no-fix sequencing decision cannot satisfy closure; report that evidence separately.
