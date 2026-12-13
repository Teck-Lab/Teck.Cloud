# Tasks

## 1. Restore full-history secret scanning

- [ ] 1.1 Security reviewer: privately compare the historical redacted scans against the prior ignore-file changes and classify each finding. Keep real or unresolved cases with the credential and repository security owners, and verify remediation through the pinned scanner; publish only aggregate disposition.
- [ ] 1.2 CI implementation owner: remove the verified BOM from `.gitleaksignore`; preserve existing scanner scope and enforcement. Resolve only verified remaining configuration defects or approved exact false positives. Check the full-history scan has no invalid-ignore warnings and no unresolved findings.
- [ ] 1.3 CI implementation owner: run clean and deleted-marker synthetic controls using the candidate ignore configuration and the pinned scanner in a disposable local repository. Require exit 0 for the clean control and 1 for the historical marker.

## 2. Recover the identity image build from HTTP 429

- [ ] 2.1 Identity image implementation owner: replace the same-endpoint retry in `src/apps/keycloak-theme/image/Dockerfile` with the image-scoped resolver; verify the generated theme JAR and preserve the pinned Guava verification. This can start independently of the finding classifications.
- [ ] 2.2 Identity image implementation owner: exercise the exact Docker build with the isolated Maven fixture, including two independent successful builds under repeated 429, as well as fail-closed checksum, double-throttle and non-throttle cases. Prove successful test builds include the theme JAR.
- [ ] 2.3 Identity image implementation owner: confirm the standard non-fixture Nx build produces the identity image and the existing full KIND job runs nonzero passing tests at the candidate revision.

## 3. Verify protected candidate and landing

- [ ] 3.1 Integration owner: review both independent proof sets on one candidate and require `Affected checks` and `Security and quality gate`: both must pass on the current PR head with GitHub's main rules enforced.
- [ ] 3.2 Release owner: confirm the actual landing SHA and fresh full-history scan, image build, full KIND suite and both required contexts on that exact SHA. A skipped suite, a superseded SHA or a CI-local image assumed pullable elsewhere is not proof.
