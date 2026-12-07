## 1. Establish hosted evidence while native blocking remains

- [ ] In the current affected container lane, capture raw full/fixable reports and local image/source/checkout/run provenance; retain the exit-1 native gate.
- [ ] Bind the downloaded artifact to the evidence-only candidate and obtain independent readback of both raw scan reports, scanner semantics, and matching local image provenance before activation.

## 2. Enforce complete evidence and the exact expiry

- [ ] Replace the native gate invocation only after evidence readback, retaining both raw JSON scans. Add the exact status/version/multiset decision and separate decision artifact with no effect on scan scope.
- [ ] Prove completeness and expiry through `node --test tools/check-keycloak-image-vulnerabilities.test.mjs`, including an unrelated fixable finding present only in the full report, multiplicity mismatches, wrong image, clean report pair, and unchanged input bytes.

## 3. Prove the hosted candidate and retain delivery controls

- [ ] Verify raw report and decision readback from the same commit, tested checkout and job attempt; prove only the reviewed tuples were accepted and the retained Commerce and security checks ran.
- [ ] Verify independent current-head review, required integration CI and the clean removal/rollback path. Do not treat historical runs or a published registry image as candidate evidence.
