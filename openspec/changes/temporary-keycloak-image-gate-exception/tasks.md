## 1. Explain the existing gate before changing the pin

- [ ] Keep scanner settings and native enforcement. Isolate raw reports in runner temp, verify image and attempt identity, and publish only provenance, complete allowlisted projections and bounded summary. Exercise the actual CLI and both upload boundaries with synthetic secret markers in `node --test tools/summarize-keycloak-image-scan.test.mjs` and run `bun run test:tooling`; confirm raw inputs are unchanged and no marker reaches output or upload paths.
- [ ] Publish diagnostics-only `D` with the old pin. Before publishing `H`, require a normal exact-candidate PR run that really failed on native findings, failed `Affected checks`, and produced the matching summary and safe artifact in that attempt. Inspect the dedicated ZIP and any broad image evidence ZIP. Clean, skipped, timed out, scanner-error or incomplete evidence is a hold; no historical run, fixture, artificial failure or manual rerun substitutes.

## 2. Remediate and verify the themed candidate

- [ ] In `H` on top of `D`, pin the reviewed 26.8.2-4 index in both Keycloak Dockerfile stages and the runtime descriptor. Check that the input, local tag and build options match the plan and the source diff contains only the intended pin changes.
- [ ] On exact `H`, verify native success without suppressions, an empty same-image gate projection and that both supporting projections omit all three known CVEs. Verify the ZIP and both report identity bindings from the same attempt, and prove startup, readiness and authentication/authorization with the rebuilt theme image.

## 3. Preserve delivery and recovery controls

- [ ] Verify independent current-head review, required exact-candidate checks, landed integration tree and refreshed integration evidence. Confirm reverting all three pin placements would restore the known blocked baseline, retaining diagnostics and without data migration or deployment.
