# CI and security follow-up backlog

The new repository adopts useful controls from Teck.Monorepo without copying its
service names, publication credentials or placeholder checks. This list separates
working local implementation from GitHub activation and application-dependent work.

## Implemented now

| Control                      | Implementation                                                                                                     |
| ---------------------------- | ------------------------------------------------------------------------------------------------------------------ |
| Affected CI                  | [CI scope](ci.md#ci-scope), separate unit and integration jobs, affected Aspire and KIND suites                    |
| Browser E2E                  | [Aspire journeys](testing.md) for Commerce and identity, with Playwright                                           |
| Merge queue                  | Both required workflows handle [merge groups](ci.md#merge-queue) for main                                          |
| Releases                     | Release notes, candidates and stable releases plus [Keycloak image publication](supply-chain.md#current-scope)     |
| Dependency and secret audits | Full dependency audits on main. Gitleaks scans incoming commits and all refs weekly or on demand                   |
| Candidate image scanning     | Trivy checks affected builds on intermediate PRs and all builds on main, weekly and manual runs                    |
| Code scanning                | CodeQL C#, JS/TS and Actions with extended queries                                                                 |
| PR dependency delta          | Dependency Review on every PR plus new Bun and NuGet lockfile resolutions on intermediate PRs                      |
| Configuration scan           | Trivy blocks high/critical misconfigurations, retains SARIF; scans source, excludes generated outputs              |
| Kubernetes manifests         | Rendered local overlay: Kubeconform built-ins, Kubescape NSA high/critical posture, tested Kyverno workload policy |
| Workflow quality             | Checksum-pinned Actionlint, pinned Zizmor, Conventional Commit squash-title validation with tests                  |
| Updates                      | Weekly Dependabot for Bun, NuGet and Actions; aligned Nx group; seven-day version cooldown; no automatic merge     |
| Repository posture           | Weekly/main/manual OpenSSF Scorecard JSON, advisory, no publication to the Scorecard service                       |

## Activation before relying on the gates

- [ ] TODO — Nightly regression. Decide the runner budget and failure owner before
      scheduling full unit, integration, browser and both KIND modes. Include
      performance scenarios only with agreed workloads and thresholds. No nightly
      regression workflow is enabled.

- [ ] Complete the repository protections, feature configuration and successful-run evidence
      in [supply-chain.md](supply-chain.md). Local syntax/scanner/build success does not
      prove GitHub token permissions, feature configuration or branch protection.
- [ ] Review the initial Scorecard report, record justified findings and fix actionable
      ones. Do not add a numeric pass threshold until its checks are applicable to this
      public repository. Keep it outside the blocking PR security gate.
- [ ] Review the first Dependabot PRs for all three ecosystems. Verify central NuGet
      props and Nx grouping update together and all gates actually run. Security updates
      are not delayed by the version-update cooldown.

## Remaining work

| Work                              | Trigger and acceptance criteria                                                                                                                                                                     |
| --------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Application image release         | Before publishing Commerce images, select changes since the last successful publication. Prove an earlier unshipped change is included.                                                             |
| Package/image SBOM and provenance | Extend provenance to new artifacts. Generate SPDX/CycloneDX for each exact digest, scan it and verify the attestation before promotion.                                                             |
| Permanent artifact distribution   | First feed/registry/release publication. Retain verified bytes, provenance and verification policy beyond Actions retention. Prove download/verification outside the producing run.                 |
| Scheduled image rescanning        | Rescan immutable supported release digests and report newly disclosed vulnerabilities without rebuilding or silently changing tags.                                                                 |
| VEX                               | Real vulnerability triage. Require evidence and ownership for affected/not-affected decisions; do not automatically claim not-affected from scanner absence.                                        |
| OpenGrep SAST rules               | First application slices. Select pinned rules that add value beyond CodeQL/analyzers and test both bad/good fixtures. Do not gate on a mutable automatic ruleset or silently ignore scanner errors. |
| OpenAPI lint/breaking changes     | Compare generated service documents and public gateway contracts with their released versions. Prove that incompatible changes fail.                                                                |
| Preview DAST and API fuzzing      | First reachable application preview. Add ZAP, Schemathesis and security-header checks against an allowlisted disposable target; prove authenticated flows and avoid production mutation.            |
| Mobile tests                      | After the user selects a strategy. Preserve React Native workspace support; do not choose a runner prematurely.                                                                                     |
| Dependency auto-merge             | After stable branch protection/gates. Limit eligibility, use authorized App automation, prove failed checks block merging, and retain human review for major/security-sensitive changes.            |
