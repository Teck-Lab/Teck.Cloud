## 1. Bind the historical diagnostics and remediation

- [ ] Read the original hosted failure, workflow summary and safe archive from run `47948918883`, attempt 1, checkout `349482cec3cd75f85ee13376c42a482a37758603`. Verify failed native image gate and failed aggregate, upload ID/digest, same-attempt provenance, matching blocker rows and safe member inventory. If unavailable, record missing proof and hold acceptance. Do not republish diagnostics or rerun the old image.
- [ ] Verify the historical pin delta changed only both Dockerfile stages and the base in the runtime descriptor. Confirm the remediated pin and diagnostics are retained on the resumed source and tested merge. Do not republish the pin delta or restore the old pin.

## 2. Verify each current candidate

- [ ] On exact resumed backend and integrated checkouts, require non-skipped native success, empty same-image gate projection, both supporting projections excluding the three known CVEs, and matching run, attempt, parents and archive. Verify real themed startup, readiness and authentication/authorization through the existing lanes.
- [ ] On both exact trees, run `node --test tools/summarize-keycloak-image-scan.test.mjs` and `bun run test:tooling` with pinned inputs. Confirm raw fixture bytes are unchanged, the synthetic marker cannot reach summary, logs or upload paths, and actual hosted archive membership is safe. Missing, mismatched or skipped evidence is not a pass.

## 3. Preserve delivery and recovery controls

- [ ] Verify independent current-head review, required exact-candidate checks, landed integration tree and fresh integrated proof. Inspect rollback scope without applying it: three placements together, retain diagnostics, no data change or deployment.
