## 1. Explain the existing gate before changing the pin

- [ ] Keep native settings and render the same-gate SARIF and step outcome into the Actions summary; retain it and SARIF with the existing raw evidence. Exercise blockers, a clean scan, operational/report errors and safe rendering in `node --test tools/summarize-keycloak-image-scan.test.mjs` and `bun run test:tooling`.
- [ ] Publish diagnostics-only `D` on the existing PR. Read the actual normal run's native gate conclusion, Actions summary and same-attempt evidence before publishing the digest. Verify that a finding still fails the required check and identifies the package and versions.

## 2. Remediate and verify the themed candidate

- [ ] In `H` on top of `D`, pin the reviewed 26.8.2-4 index in both Keycloak Dockerfile stages and the runtime descriptor. Check that the input, local tag and build options match the plan and the source diff contains only the intended pin changes.
- [ ] On the exact remediated candidate, verify native success with no suppressions and all three known CVEs absent from both unsuppressed reports; match the summary and SARIF to the same image and attempt. Verify actual startup, readiness and authentication/authorization checks with the rebuilt theme image.

## 3. Preserve delivery and recovery controls

- [ ] Verify independent current-head review, required exact-candidate checks, landed integration tree and refreshed integration evidence. Confirm reverting all three pin placements would restore the known blocked baseline, retaining diagnostics and without data migration or deployment.
