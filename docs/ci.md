# Affected CI and releases

GitHub Actions uses Nx's dependency graph, full Git history and nrwl/nx-set-shas.
PRs compare against their base; main compares against the last successful CI run
so failed changes are not skipped. Without a successful baseline, select everything.

The scope job resolves NX_BASE and NX_HEAD and uses the Nx graph and changed files
to select jobs in `tools/ci-scope.mjs`. Fast checks start alongside image builds.
Workspace configuration, formatting and tooling always run. The Keycloak job
prepares one candidate for browser, integration, static Wolverine and KIND jobs.
These jobs can start while other affected images build. The final gate requires
all selected image builds. Static handler verification exercises generated paths independently.

| Change                                                | PR targeting integration/*                                               | PR targeting main, push to main or other target                           |
| ----------------------------------------------------- | ------------------------------------------------------------------------ | ------------------------------------------------------------------------- |
| Backend or shared build inputs                        | Affected build, architecture and application tests, incremental coverage | Affected build and application tests, full architecture and full coverage |
| Shared web controls, styles or tokens only            | Affected components, image and identity browser                          | Same                                                                      |
| Cluster, deployment, identity image or AppHost inputs | Sandbox KIND                                                             | Full KIND                                                                 |
| Cluster mode selection and mode-specific assertions   | Sandbox KIND                                                             | Full and sandbox KIND                                                     |
| Documentation only                                    | Workspace checks and affected targets                                    | Same                                                                      |

Use the target branch, never the source branch, to select child behavior. Mixed
changes retain the applicable backend checks. The [coverage job](coverage.md)
owns .NET unit and integration execution when selected. PRs into main run both
suites in full. A push to main can reuse those reports for the identical merged
Git tree after checking the baseline again. Manual CI runs use fresh tests.
The fast job still runs
affected component tests. UI-only changes skip Redis failover and cluster setup.
KIND selection uses platform paths, including identity fixtures, CI and Nx configuration.
Deployment changes select KIND even if Nx lacks a manifest edge. An indirect
dependency from KIND to ordinary service code alone does not start a cluster.
CI supplies the Sentinel address and installs verified KIND, kubectl and Helm.
Each selected KIND matrix entry runs fresh and must succeed. The **Affected checks**
gate rejects missing scope outputs, unexpected skips, failures and cancellations.
Evidence artifacts are named by job and mode. Security and publication gates still apply.

Bun restores use the frozen lockfile. Every .NET CI restore uses locked mode,
including CodeQL and the candidate builder; pack reuses the restored graph with
--no-restore. CI-wide MSBuild policy also protects implicit restores. Dependency
updates must regenerate and review the affected packages.lock.json files.

CI records affected projects and image projects as artifacts, and builds affected
container:build targets. Shared .NET/TS changes select their transitive consumers.
Declare graph edges for codegen, runtime contracts and E2E. Declare all external
inputs such as deployment files and image build contexts. Avoid directory-only
service discovery as the release selector.

## Proposed Sprint 1 CI changes (pending workflow landing)

[PR #81](https://github.com/Teck-Lab/Teck.Cloud/pull/81) proposes the changes in
this section. The current main selection table and guidance above remain
in force until that workflow lands. Verify the workflow and results at the
candidate revision before claiming any mode ran or was reused.

Keep two bounded coverage workers draining one project queue. The
[proposed coverage worker failure handling](test-tooling.md#proposed-coverage-worker-failures)
reports actionable failures and focused reruns before the final ordered result,
without hiding failures or weakening the ratchet. In `fast`, move inexpensive
workspace configuration, formatting and tooling checks before .NET restore.
Keep independent jobs parallel.

### Proposed KIND policy

- **PR into `integration/*`:** No KIND. Keep the existing fast `kubernetes-manifests`
  job in `security.yml` (render, Kubeconform, Kubescape and Kyverno), configuration,
  dependency and security checks, and applicable app, static and coverage checks.
  Static manifest checks do not prove live CRDs.
- **PR into `main`:** Run `full` fresh for deployment, platform, cluster-test,
  shared-build or deployed-image inputs. Run both `full` and `sandbox` fresh only
  when a changed path matches the explicit mode-selection list in candidate #81
  `tools/ci-scope.mjs` (CI scope and workflow, ambient identity manifests,
  AppHost kind/startup files, and the named cluster, platform and identity proof
  tests) or is a matched platform path containing `sandbox`; ordinary selected
  platform inputs such as `KindCommonPlatform.cs` run `full` only. Ordinary
  application code with no deployed-input edge and prose-only changes select no
  KIND. A passing `full` run is not proof that `sandbox` ran.
- **Push to `main`:** Use the same affected-mode selection. For each selected mode,
  reuse only verified, equivalent successful execution for that mode on a
  same-repository PR targeting `main`; otherwise provision it fresh.
- **`workflow_dispatch`:** Required `kind_mode` choice: `sandbox`, `full` (default),
  or `both`. It overrides diff selection only for KIND and runs the chosen modes
  fresh. It never replaces required PR or push checks.

Select by target, not source branch. Use changed manifests and the exact image
inputs of deployed workloads, including transitive dependencies and fixture
lockfiles, rather than all changed images or AppHosts. Consider both old and
new paths on deletes and renames. Select conservatively when deployment impact is
uncertain; a failed scope calculation is not an empty scope. Other non-child PR
targets retain conservative affected selection.
CI supplies the Sentinel address and installs verified KIND, kubectl and Helm.
For on-demand local sandbox proof, run `TECK_KIND_MODE=sandbox bun run test:kubernetes`.
Local runs do not replace required CI. Nightly regression remains TODO in the
[CI roadmap](ci-roadmap.md#activation-before-relying-on-the-gates).

### Proposed reuse versus fresh execution

On a push to `main`, verify evidence independently for each already-selected mode:

- Correlate the landing SHA to one merged, same-repository PR targeting `main`.
  Use GitHub-native metadata to verify the successful `ci.yml` PR run for its
  final head, matching repository, workflow, event, PR and exact run attempt.
  Require exactly one `Kubernetes E2E` matrix job for that mode and an actually
  successful `Selected Kubernetes E2E` step.
- Require one valid, unexpired success artifact for that run, attempt and mode,
  backed by nonzero `Kind.E2ETests` results. Validate its fields against GitHub
  and Git: verify the tested merge commit and its PR head/base, then require its
  tree to equal the push tree. A matching PR head SHA or a claim in a receipt
  alone is not proof of the tested tree.
- Require the same runner image and equivalent inputs for that exact mode,
  including the workflow, pinned tools, config, lockfiles and immutable image/chart
  inputs. If an input cannot be resolved and compared, execute the mode fresh.

Forks, direct pushes, stale, wrong-attempt, duplicate, malformed or missing
evidence, failed lookups, and failed, cancelled or skipped test steps all require
fresh execution. Lookup uses job-scoped read-only access. Reuse transfers evidence,
not images: runner-local images are not published or pulled across machines for reuse.
Record the mode and whether it executed or reused proof, with the tested tree and
prior PR/run attempt on reuse. Do not claim a live result when evidence is unavailable.

Every selected mode stays in the matrix and must succeed. A fresh execution's real
failure propagates; a reused mode succeeds only after verification, not by skipping
its job. **Affected checks** still rejects missing scope outputs, unexpected skips,
failures and cancellations. Evidence is named by job and mode. The **Security and
quality gate** and existing security, branch and publication rules still apply.

Hosted same-tree KIND reuse is unverified: the tooling tests did not run a cluster
or verify hosted reuse. On current main, selected modes run fresh until the
workflow lands and hosted evidence establishes reuse.

## Publication boundary

container:build identifies a deployable unit; libraries have no image target.
container:push is side-effecting and never cacheable. container:build also defaults
to no cache: replaying a cached log cannot restore an image into the container daemon.

GitHub release metadata is enabled for the repository. Release Drafter uses
Conventional Commit PR titles to group changes and calculate one repository version.
It includes documentation and deployment changes as patch releases. Once CI and
Security and quality pass for the exact current main commit, the Release
candidate workflow updates the stable draft and publishes an RC for that commit.
Each completed check triggers one evaluation; runs with unfinished or failed
checks exit without publishing. The last successful check can publish the RC.
If main advances before verification finishes, the superseded commit does not
receive a separate RC. Re-running CI for the same commit does not intentionally
publish another RC.
The Publish stable release workflow is manually dispatched from main, checks those
same workflows for the exact current main commit, requires a matching stable draft,
and publishes it. Backstage can dispatch this workflow later without changing the
release logic. These GitHub releases contain notes and tags, not application images,
NuGet packages or attested binaries.

The Release candidate workflow also publishes the tested Keycloak archive from
the successful main CI run to GHCR. When the theme is unaffected, CI looks up
the source fingerprint tag, verifies the digest's provenance and loads that
digest under the local test tag. A missing image triggers a source build,
including on the first run. A failed attestation or fingerprint mismatch stops
reuse. PRs cannot publish.

Other application publication remains deferred until actual deployable projects and
registry coordinates exist. Add Nx Release groups only if independent application
versioning is needed; do not introduce a second version calculator for the
repository release. Publication selection must compare with the last successful
publication, not just the latest successful CI build, preserving unshipped changes
across deferred or failed releases. Coordinate image versions and immutable
manifest references.

PR jobs use read-only permissions without publishing credentials. Release jobs must
validate the intended trusted revision and use the authorized GitHub App workflow
for signed repository changes. Do not copy bespoke legacy release scripts without
a concrete requirement.

## Security

Security CI runs on PRs, main and weekly. It audits all NuGet dependencies including
transitives, Bun's lockfile and Git history with checksum-pinned Gitleaks. Dependency
findings at any severity and secret findings fail their job. The locked NuGet
restore audits every project and fails on missing audit coverage or feed errors.
The security-audits artifact includes nuget.log, bun.json and stderr logs.
Failed dependency checks also print both output streams in the job log.
CodeQL scans C#, JavaScript/TypeScript and Actions with the extended
security suite and uploads findings. C# is built under tracing, including generated
code. There is no personal token or publication credential in these jobs.

Require Affected checks and Security and quality gate in repository rules. Each
workflow publishes its own result directly, without a polling job. A PR title
edit reruns the combined Security and quality workflow so its gate reflects the
new title. CI keeps its result for the unchanged head commit.

Teck.Cloud is public. Enable code scanning and add a code-scanning ruleset to block
the selected alert severities:
a successful CodeQL analysis/upload alone does not mean zero findings. These server
settings have not been changed locally. Workflows need a pushed commit to run on
GitHub; local validation cannot claim a GitHub Actions pass.

The aligned Nx 24.1 beta uses minimatch 11 without a local package patch. The Bun
override keeps transitive minimatch instances on 11.0.8 for GHSA-g3hv-75wg-m249.
The Nx glob regression tests cover project selection, cached file matching,
generator tree globs and release branch matching; retain them through upgrades.
Return to aligned stable Nx packages when their minimatch integration is available.
The affected image lane builds candidates without a Keycloak-specific Trivy scan.

## Additional gates and provenance

The Security and quality workflow validates Conventional Commit PR squash titles
(including on title edits), workflow syntax/shell scripts with Actionlint, and
workflow security with Zizmor. Inputs such as PR titles are passed as
environment data, never interpolated as shell code. External actions are pinned
to full commit SHAs. Actionlint and Gitleaks downloads are checksum-verified.

The Security and quality gate also requires Trivy configuration scanning
(high/critical findings), rendered local identity manifest checks and, on PRs,
Dependency Review (low and above). Kubeconform validates built-in resources
strictly. The operator and Gateway API CRDs are explicitly skipped by this
offline schema check; the KIND E2E lane applies those real resources against
installed CRDs. Kubescape scans the rendered local identity resources against
the NSA framework and blocks high/critical posture findings. The current local
baseline has three medium findings for non-root checks and network isolation;
they remain visible in the JSON artifact. Kyverno tests the workload policy with good/bad fixtures and
applies it to the same rendered overlay. The ambient manifest is appended for
full-mode coverage; sandbox mode does not install mesh CRDs. These local checks
do not establish a production overlay security posture.
On PRs, Dependency Review supplies newly added package versions to
`tools/check-dependency-licenses.mjs`. Known disallowed licenses (including GPL,
AGPL, SSPL and BUSL) fail; approved permissive licenses pass. Missing,
unrecognized or ambiguous licenses warn without blocking. The policy also warns
for Verify NuGet packages and FluentAssertions 8+ so reviewers inspect their
published-package terms, which may differ from source SPDX metadata. This is a
curated watchlist, not automatic detection of every maintenance fee. The check
covers changed versions reported by GitHub's dependency graph, not an inventory
of every existing package. Dependency Review also shows known OpenSSF Scorecard
scores for changed dependencies and warns on low scores. A malformed Dependency
Review output fails the job.

A dependency-review failure cannot
be hidden as an intentional skip on a PR. Generated build output is excluded from
configuration scanning; source manifests are included. The deliberately insecure
Kyverno negative fixture is excluded from Trivy configuration scanning and is
required to fail in the Kyverno policy tests. CodeQL alert blocking still
requires the GitHub code-scanning ruleset described above.

Dependabot checks Bun, central NuGet packages and Actions weekly. Nx updates stay
together. Version updates wait seven days; security updates do not. Updates still
need all applicable checks and review. OpenSSF Scorecard runs as an advisory job
in Security and quality on main, weekly and manual runs. It retains an Actions
artifact and publishes results to the Scorecard service for the README badge.
Only that job has OIDC token permission. Its score does not block the security gate.

See [supply-chain.md](supply-chain.md) for the Keycloak provenance boundary.

[ci-roadmap.md](ci-roadmap.md) records everything deliberately deferred, the trigger
for implementing it and the evidence needed to accept it.
