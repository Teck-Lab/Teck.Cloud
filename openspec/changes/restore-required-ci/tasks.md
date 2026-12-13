# Tasks

## 1. Restore full-history secret scanning

- [ ] 1.1 Security reviewer: privately compare the historical redacted scans against the prior ignore-file changes and classify each finding. Keep real or unresolved cases with the credential and repository security owners, and verify remediation through the pinned scanner; publish only aggregate disposition.
- [ ] 1.2 CI implementation owner: remove the verified BOM from `.gitleaksignore`; preserve existing scanner scope and enforcement. Resolve only verified remaining configuration defects or approved exact false positives. Check the full-history scan has no invalid-ignore warnings and no unresolved findings.
- [ ] 1.3 CI implementation owner: after approval, add the required `Verify synthetic history scan control` step to the existing hosted `Dependencies and secrets` job, after the unchanged production scan and before its unchanged audit upload. Run with the checked-out ignore bytes and pinned scanner in a disposable runner-temp repository with no remote. Require clean exit 0 with no findings, deleted-marker exit 1 with the expected synthetic finding, and no invalid-ignore warnings. Record sanitized proof on the exact signed repair PR run (PR head, tested SHA, ignore blob and attempt); Delivery repeats on the exact landing SHA. No fixture or reports are published.

## 2. Recover the identity image build from HTTP 429

- [ ] 2.1 Identity image implementation owner: replace the same-endpoint retry in `src/apps/keycloak-theme/image/Dockerfile` with the image-scoped resolver; verify the generated theme JAR and preserve the pinned Guava verification. This can start independently of the finding classifications.
- [ ] 2.2 Identity image implementation owner: run `Keycloak Maven proof` on the exact candidate. Require `primary-ok`, two `maven-429` builds, `guava-429`, `maven-checksum`, `guava-checksum`, `both-429`, and `maven-403` with endpoint, checksum, and Docker-local image evidence in the attempt-specific artifact. Require the dedicated single-member `proof.json` archive, verified by same-run download of the exact artifact ID and byte comparison.
- [ ] 2.3 CI implementation owner: preserve Nx affected selection and exercise the scoped fallback for a resolver change that does not select `Kind.E2ETests`. On the hosted full KIND job, prove the exact candidate source tree, standard runner-local identity image build, and nonzero passing full-mode test count. Require the dedicated four-member KIND artifact, verified by same-run download of the exact artifact ID and byte comparison.

## 3. Verify protected candidate and landing

- [ ] 3.1 Integration owner: review both independent proof sets on one candidate and require `Affected checks` and `Security and quality gate`: both must pass on the current PR head with GitHub's main rules enforced.
- [ ] 3.2 Release owner: confirm the actual landing SHA and fresh full-history scan, both required contexts, and a Docker-local identity build plus nonzero passing hosted full KIND test count on that exact SHA. Require the exact attempt evidence; a skipped suite, a superseded SHA or a CI-local image assumed pullable elsewhere is not proof. Verify landed evidence before completing delivery. Require the same-run verified four-member dedicated KIND artifact from the exact landing attempt.
