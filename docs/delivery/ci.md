# Affected CI and releases

GitHub Actions uses Nx's dependency graph, full Git history and nrwl/nx-set-shas.
PRs compare against their base; main compares against the last successful CI run
so failed changes are not skipped. Without a successful baseline, select everything.

The fast job runs [the template smoke test](../development/service-templates.md#verification)
when the generators, shared kernel, architecture rules, CI workflow or build inputs change.

## Automated PR feedback

PR Agent summarizes and reviews same-repository pull requests opened, reopened or
marked ready by people or `teck-agent[bot]`. Drafts and other bots skip automatic
feedback. Owners, members and collaborators can comment `/review`, `/describe`,
`/improve` (an alias for `/review`) or `/ask <question>` on a PR. Use `/review`
for a fresh assessment after pushing corrections. A single summary comment explains
the behavior change and includes a diagram when relevant. The workflow removes
the repeated title from that comment and keeps the file walkthrough collapsed.
The PR title, description and closing links stay intact.

Grant Teck.Cloud access to the organization Actions secret `LITELLM_API_KEY`.
Allow the dedicated virtual key to call both `deepseek-v4.1-flash` and
`gpt-6-luna` directly. PR Agent streams requests through LiteLLM with a
PR-specific session ID and requests high reasoning effort. If DeepSeek hits
its output limit without returning any text, PR Agent tries Luna without
repeating the request on DeepSeek. The 20-minute job limit covers the summary,
review and fallback together. Feedback is advisory and does not satisfy
independent review.

## Independent PR reviews

Review the diff against the intended target and check the evidence for the
requested behavior. Use GitHub's **Review changes** action or the
[pull request review API](https://docs.github.com/en/rest/pulls/reviews#create-a-review-for-a-pull-request)
with the full reviewed head SHA as `commit_id`. Recheck the target and head
before submitting. If either changed, review the delta first.

- Submit `APPROVE` for an independent pass or `REQUEST_CHANGES` for a blocking
  finding. Include the evidence and identify the affected files. Use comments
  for nonblocking suggestions. Resolve threads after checking the correction.
- The reviewer must be distinct from the PR author and the writer. Use only
  the reviewer credentials assigned to the task. Reuse an existing review for
  the same verdict, target and head to avoid duplicate reviews on retries.
- When a separate GitHub reviewer is unavailable, retain the review evidence
  in the existing workflow. It does not count as a GitHub approval. Follow the
  live branch rules. Never approve automatically from passing checks.

Before requiring approvals on a branch, verify that GitHub counts a review on
a representative PR and that an updated diff gets a fresh review. Check that
the reviewer can address outstanding threads and that the reviewed change can
enter the merge queue where applicable.

## Integration PR ownership

Keep the original writer, branch and checkout for review corrections, CI
failures and conflicts. Link the child to its own PR into the recorded
integration branch. Keep interim repairs separate from the parent's closing
PR. Request independent review while CI runs. Provide screenshots for visual
changes and respect any required human preview before enabling a merge.

For Multica delivery, verify independent approval in both Multica and GitHub
for the same target and full head SHA. Only the explicitly authorized publisher
may request a squash. Never write directly to integration.

## Merge queue

The `main` ruleset requires GitHub's merge queue, configured for one PR at a
time with squash and all checks green. Check the live rules on the actual
target. The queue applies only to `main`.

### Integration branches

For child and prerequisite PRs into `integration/*`, the assigned publisher
may request **squash auto-merge** while required CI is pending only with
explicit authorization for that PR. Verify the target, independent approval
on the exact head, acceptance and absence of holds. Require live rules
enforcing both required checks, at least one approval and dismissal of
stale approvals.

Supply the approved head SHA with the request. This guards submission only.
GitHub dismisses stale approvals based on the diff and cannot enforce an
external hold. Use early auto-merge only when everyone routes every head
update (even with an identical diff), retarget and new hold through the
publisher. The publisher must cancel the request and confirm the PR remains
open with auto-merge off before the change takes effect. Renew review and
checks after any head or target change.

If any safeguard or this coordination is unavailable, wait for green CI.
Once CI passes, verify the live target, approval, acceptance and holds again.
If no request is active, squash using the approved SHA as the expected head.

### Queue for main

Bind approval to the repository, PR number, target branch and full PR head SHA.
If only the tip of `main` advances, keep working. Let the queue combine the
reviewed head with the latest base. Sync only for a conflict, an affected
contract or an actual branch requirement. Preserve explicit acceptance pins
and holds. A new PR head or retargeted PR needs fresh review and checks.

After acceptance, review and required PR checks pass, request queue entry for
the approved head through the authorized publisher. An auto-merge request can
remain pending. Wait for GitHub's queue or merge result before claiming either.
If a PR is removed, diagnose the reported check or conflict before resubmitting.
Do not bypass the queue or push a correction while auto-merge or queue entry
is active.

Both required workflows run on `merge_group.checks_requested`. **Affected checks**
and **Security and quality gate** run against GitHub's synthetic commit. A new
group SHA alone does not change the reviewed PR head. Nx compares `base_sha` to
`head_sha` for the whole group using the lanes for a PR into `main`. Queued runs
cannot publish releases. Investigate missing checks on the group SHA itself.

### Final PR recovery

Keep the reviewed child squash flow. The normal Product final PR goes from
`integration/*` to `main`. Bring over a missing prerequisite through a reviewed
child only when needed. A squash copies content without recording the other
branch as a parent. Repeating it cannot advance the merge base.

1. **Classify the conflict.** Check the live target, head and common ancestor.
   Keep ordinary repairs on the existing PR. If a trial merge still conflicts
   because earlier squashes already brought the relevant changes into integration,
   use the exception below. A newer base, a pending check or a failed build alone
   never triggers replacement. Confirm the old PR is unqueued with auto-merge off.
2. **Reconcile once.** Keep the same issue, publisher and checkout. Preserve
   unpublished work. Identify the accepted feature changes against the last
   verified main inputs actually incorporated. Reconcile those changes onto
   current `main`, keeping intervening fixes. Inspect overlapping edits, removals,
   renames and modes. Never copy the entire old tree over a newer base. Recheck
   affected tests and acceptance, including any changed evidence inputs. Record
   the base, accepted source and tested Git tree. Preserve explicit holds and
   pins. Reopen only a material change to the approved scope or constraints.
3. **Publish the tested result.** For Multica, the assigned publisher uses
   GitHub App MCP to create a dedicated `delivery/<issue>-<slug>` branch from
   the verified main commit. Respect live rules. Reuse an existing branch only
   after confirming ownership and progress. Publish ordinary file changes in
   one or more commits, including deletions and old rename paths. Verify the
   new tip descends from the base and its tree matches the tested tree. No
   single-commit or identical local SHA requirement applies. Reconcile uncertain
   writes before retrying. Never emulate a merge commit with file writes,
   force-push, or write directly to integration or main.
4. **Replace the final PR.** Keep the original open until the replacement
   targets `main` with the verified head, intended diff and correct closing
   references. Link the replacement to the same parent before unlinking the
   obsolete PR. Verify the completing association, then close the superseded
   PR without merging it. Preserve all unrelated links and holds. Require
   fresh independent review on the replacement PR and full head, required CI,
   acceptance and the normal merge queue. No previous verdict transfers.

## CI scope

**Build and fast checks** runs `bun run verify:openspec` on every PR, including
those targeting `integration/*`, on merge groups and on pushes to `main`.
It runs even when the change is limited to documentation or preview tooling.
The pinned CLI strictly validates active changes and canonical specifications,
then checks archived changes for unfinished tasks. A failure blocks **Affected checks**.

During plan review, verify that each proposed test can run in its intended
environment and access the evidence it needs. Passing OpenSpec validation alone
does not establish that the implementation meets the acceptance criteria.

The scope job resolves NX_BASE and NX_HEAD and uses the Nx graph and changed files
to select jobs in `tools/ci-scope.mjs`. Fast checks start alongside image builds.
Workspace configuration, formatting and tooling always run. The Keycloak job
prepares one candidate for browser, integration, static Wolverine and KIND jobs.
Every other affected Nx `container:build` target gets its own runner, with up to
four concurrent builds. Service and identity fixture Dockerfiles restore locked
dependencies and publish inside the build stage, so those targets have no host
build prerequisites. Nx still follows project dependencies when selecting images.
These jobs can start while other affected images build. The final gate requires
all selected image builds. Static handler verification exercises generated paths independently.

| Change                                                | PR targeting integration/*                        | PR targeting main, push to main or other target |
| ----------------------------------------------------- | ------------------------------------------------- | ----------------------------------------------- |
| Preview scripts and tooling tests only                | Tooling, layout, formatting and OpenSpec checks   | Same                                            |
| Ordinary service, unit or integration C# source       | Affected build, architecture and test suites      | Affected build, architecture and test suites    |
| Shared inputs and contracts                           | Nx-selected consumers and tooling tests           | Same                                            |
| Shared web controls, styles or tokens only            | Affected components, image and identity browser   | Same                                            |
| Cluster, deployment, AppHost or deployed build inputs | No KIND                                           | Fresh `full` KIND                               |
| Mode selection or sandbox-specific platform inputs    | No KIND                                           | Fresh `full` and `sandbox` KIND                 |
| Documentation only                                    | Workspace, formatting, OpenSpec and layout checks | Same                                            |

Use the target branch to select child behavior. The [tooling allowlist](../../tools/documentation-only.mjs)
covers the Aspire preview script and top-level tooling tests, optionally
with documentation. The shortcut permits only the root and tooling suites.
The fast job runs [affected contract checks](../../contracts/README.md#verify-from-the-repository-root)
with `bun run verify:contracts` using the same baseline. Nx caches validation
per transport. Compatibility checks read the selected Git baseline. Each
transport's `contract-test` runs its domain tests without a cached result.

The fast job runs `bun run nx affected -t test:tooling`. Each `tools/*.test.mjs`
suite tracks itself and its matching script. Declare additional inputs in
the tooling plugin options in `nx.json`. Use `bun run test:tooling` locally for all suites.

CI matches unit and integration projects to Nx by directory, including custom
project names. Only affected consumers run. An empty selection skips the job.
A broken graph, duplicate root or missing test target fails planning.
List each published OpenAPI input explicitly in the consuming project. Candidate
contracts and examples select their transport checks without starting unrelated hosts.

Unit and integration jobs start independently when selected. The unit job
builds the solution in Release and runs selected unit projects. Each selected
integration project has its own runner, restores in locked mode and builds its
dependencies. Only the Infrastructure
integration job installs Chromium. Persistence skips the Keycloak download.
A failed project leaves its siblings running so the PR shows all failures.

Commerce has a 25-minute test limit, Orders has 20 minutes and each other project
has 10 minutes. A failed, empty or timed-out suite fails Affected checks. Coverage
reports remain optional. To reproduce a lane from a Release build, run
`node tools/backend-tests.mjs --unit` or pass one project path from
`node tools/backend-tests.mjs --matrix`. With no argument, the local runner
still runs both suites with two project slots.
The affected Commerce architecture tests check [EF migration completeness](../development/database-migrations.md)
for both write contexts offline. When migration sources change, the fast job also
checks history and compares the changed files with EF-generated output against
the actual target branch. PostgreSQL integration tests exercise the Host migration path.

The fast job still runs affected component tests. UI-only changes skip Redis
failover but can affect the deployed Keycloak image. Outside integration-target
PRs, KIND selection includes platform paths, identity fixtures, shared build
inputs, CI and Nx configuration. Deployment changes select KIND even if Nx
lacks a manifest edge. An indirect dependency from KIND to ordinary service
code alone does not start a cluster.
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

## KIND policy

[CI scope selection](../../tools/ci-scope.mjs) supplies the matrix to the
[CI workflow](../../.github/workflows/ci.yml). Verify each selected mode's
results before claiming it ran.

- **PR into `integration/*`:** No KIND. Keep the affected `kubernetes-manifests`
  job in `security.yml` (render, Kubeconform, Kubescape and Kyverno), configuration,
  dependency and security checks, and applicable app, static and backend tests.
  Static manifest checks do not prove live CRDs.
- **PR into `main`:** Run `full` fresh for deployment, platform, cluster-test,
  shared-build or deployed-image inputs. Run both `full` and `sandbox` fresh only
  when a changed path matches the explicit mode-selection list in
  `tools/ci-scope.mjs` (CI scope and workflow, ambient identity manifests,
  AppHost kind/startup files, and the named cluster, platform and identity proof
  tests) or is a matched platform path containing `sandbox`; ordinary selected
  platform inputs such as `KindCommonPlatform.cs` run `full` only. Ordinary
  application code with no deployed-input edge and prose-only changes select no
  KIND. A passing `full` run is not proof that `sandbox` ran.
- **Push to `main`:** Use the same affected-mode selection and run every selected
  mode **fresh**, even if PR checks passed for the same Git tree.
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

### Fresh execution and diagnostics

Every selected matrix entry loads the shared Keycloak archive from the same run,
sets `TECK_KIND_MODE` to its mode and runs the cluster test with CTRF reporting:

```sh
mkdir "$RUNNER_TEMP/kind-results"
bun run test:kubernetes --args="--no-build --no-restore --results-directory $RUNNER_TEMP/kind-results --report-xunit-ctrf --report-xunit-ctrf-filename tests.json"
node tools/merged-kind.mjs result
```

The report must contain a passing
`Kind.E2ETests.ClusterTests.ClusterRunsManifestAndCleansUp`. Its summary must
match a nonzero test count and every test must pass. Missing, malformed, empty,
skipped, failed or unrelated results fail the mode. **Affected checks** requires
all selected modes to succeed. Even on failure, CI always uploads available
`kind-results/` and other diagnostics as `verification-kubernetes-<mode>-<sha>`
for seven days, using the tested SHA.

Each selected KIND mode runs fresh. CI can reuse a verified Keycloak image
as an input. It never substitutes a previous cluster test result.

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

Other application publication remains deferred until registry destinations
and a release process are defined. Add Nx Release groups only if independent application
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

Security CI selects checks by PR **target**. The scheduled scan runs once a week
on Monday at 05:23 UTC. Only a newer run for the same PR cancels a prior run.

| Trigger                            | Gitleaks history         | Dependency checks                                   | Images and manifests                                        |
| ---------------------------------- | ------------------------ | --------------------------------------------------- | ----------------------------------------------------------- |
| PR into a branch other than `main` | Commits unique to the PR | Dependency Review and new Bun and NuGet resolutions | Nx-affected images and deployment checks when inputs change |
| PR into `main`                     | Commits unique to the PR | Dependency Review and full audits                   | Full by default, with the path exceptions below             |
| Merge queue                        | Group base to group head | Full audits                                         | Full by default, with the path exceptions below             |
| Push to `main`                     | All commits in the push  | Full audits                                         | All                                                         |
| Weekly or manual                   | All fetched refs         | Full audits                                         | All                                                         |

For PRs and merge groups, a nonempty diff containing only Markdown anywhere
or PNG, JPEG, WebP, GIF and Mermaid diagrams under `docs/` or `openspec/` skips
image, configuration and rendered manifest scans. The [shared check](../../tools/documentation-only.mjs)
includes deletions and treats renames as delete/add pairs. MDX, configuration
files and mixed changes follow normal selection. For a tooling-only PR or
merge group, the image matrix uses Nx-affected container builds. Full dependency
and configuration checks still apply to PRs into main and to merge groups.
CodeQL, Gitleaks and dependency
checks still run. Security scans on `main` pushes, weekly runs and manual runs
keep their full scope.

Gitleaks checks `base..head` for every PR and `before..after` for pushes to
`main`, including commits that later removed a secret. Creating `main` scans its
reachable history. Missing revisions fail the scan.

For PRs, `tools/security-scope.mjs` verifies GitHub's test merge SHA and the PR
head. The merge's first parent must equal or descend from the event base.
This lets GitHub refresh the test merge when the target advances without
requiring a branch update. Changed paths, affected images and intermediate PR
lockfile comparisons use that first parent. The delta audit checks newly
resolved direct and transitive versions against GitHub's advisory database.
Inherited NuGet vulnerability warnings remain visible during builds. A missing
comparison base, a failed lookup or a new advisory at any severity fails the gate.
Configuration changes trigger a repository configuration scan. Deployment and
security policy changes also trigger the rendered manifest checks.

Full audits check the entire Bun lockfile and all NuGet projects, including
transitive dependencies. Findings at any severity, missing NuGet audit coverage
and feed errors fail the audit. The `security-audits` artifact contains nuget.log,
bun.json and stderr logs. The independent Gitleaks job blocks on secret findings
and stores redacted results in `security-secrets`. Failed dependency checks print
both output streams in the job log.

### Dependency repairs

Use this procedure within approved scope for compatible fixes confined to
package manifests and lockfiles. Major upgrades and changes to code, public
contracts, workflows or security policy follow normal delivery.

1. Check for an existing repair. Trace the advisory on the PR and its actual
   target with `bun why <package>` or `dotnet nuget why` for the affected
   project. Record the dependency path and resolved version.
2. Apply the smallest compatible change. Respect pins and aligned package
   groups. Regenerate the affected lockfile with the repository toolchain.
   Inspect the diff for unexpected resolutions. For a transitive override,
   explain why the parent still needs it and when it can be removed.
3. Use the pinned Bun version, run `bun install --frozen-lockfile` and
   `bun run security:audit`. Require both Bun and locked NuGet audits to pass,
   including for an inherited finding that an integration PR's delta check
   would miss. Keep required hooks and .NET policy checks.
4. Verify the affected consumer resolves the fixed version. For Nx, check
   project discovery with `bun run nx show projects`. Select relevant local
   tests against the actual target. Publish for independent review and CI
   once the applicable checks pass. No extra specification or unrelated
   local suites are needed for this repair alone.

Never suppress advisories, waive required checks or retry an unchanged
finding. Escalate a repair outside the authorized branch or scope.

### Hardened image registry access

Give Teck.Cloud access to two organization Actions secrets, `DHI_USERNAME`
and `DHI_PASSWORD`. Use a dedicated Docker identity with pull-only access to
the DHI build images, service dependencies, Helm charts and their runtime images. Store its read-only
access token in `DHI_PASSWORD`.
Keep these credentials separate from GHCR publication credentials.

The shared image job authenticates only when it needs a fresh build. The
security job builds every selected image independently. The affected image
job, static Wolverine verification, integration tests, application E2E and Kubernetes
tests use the same temporary Docker configuration. Static verification runs
Testcontainers fixtures. Helm reads the same file and the disposable KIND nodes
mount it read-only for image pulls. Each authenticated command removes its
configuration on exit. Local developers should log into dhi.io using their
container runtime before building these images.

GitHub withholds Actions secrets on fork and Dependabot pull requests.
If those runs need a hardened image build, the build fails explicitly.
Keep the required gates enabled and avoid running untrusted changes with
privileged triggers.

### Container and code scanning

Trivy scans locally built candidate images and blocks on fixable high or critical
vulnerabilities. Each selected image is built and scanned on the same runner
and publishes a `security-images-<project>` report. The security matrix runs up
to four jobs concurrently, independently of the affected build matrix.
The scan inventory discovers [service images](../development/service-templates.md#container-images)
from `src/services/*/*/*.Host/Dockerfile` and the matching Host projects.
Keep service directory names unique because they determine local tags.
Register other Nx `container:build` targets explicitly in `tools/security-scope.mjs`.
Full scans require the inventory and the Nx targets to agree.

CodeQL scans C#, JavaScript/TypeScript and Actions with the extended
security suite and uploads findings. C# is built under tracing, including generated
code. There is no personal token or publication credential in these jobs.

Require Affected checks and Security and quality gate in repository rules. Each
workflow publishes its own result directly, without a polling job. A PR title
edit reruns the combined Security and quality workflow so its gate reflects the
new title. CI keeps its result for the unchanged head commit.

The default branch's code scanning rule enforces alert thresholds separately
from the workflow gate. An analysis can upload successfully with blocking alerts.
The workflow requires successful CodeQL jobs even for documentation-only changes.

The aligned Nx 24.1 beta uses minimatch 11 without a local package patch. The Bun
override keeps transitive minimatch instances on 11.0.8 for GHSA-g3hv-75wg-m249.
The Nx glob regression tests cover project selection, cached file matching,
generator tree globs and release branch matching; retain them through upgrades.
Return to aligned stable Nx packages when their minimatch integration is available.

## Local commit checks

Use the repository's Bun lockfile and install Gitleaks on PATH (CI uses 8.30.1).
Run `bun run hooks:install` after `bun install --frozen-lockfile` in a trusted clone.
Rerun the install command when upgrading from commit-only hooks. Linked worktrees
normally share hooks. Keep the existing Git hook path and Multica's
`prepare-commit-msg` hook. Before .NET builds in a fresh checkout or after
dependency changes, run `dotnet restore Teck.Cloud.slnx --locked-mode`.

- Pre-commit runs Gitleaks on the staged diff and Biome on staged paths.
  In parallel it checks C# whitespace with `dotnet format whitespace`, parses all
  documents in staged YAML files, checks GitHub workflows with actionlint
  (1.7.12) and checks Terraform files with `terraform fmt -check` (1.17.3).
  Install the latter two tools on PATH when editing those files. These checks
  leave files untouched. File-based checks can see unstaged edits in partially
  staged files, so review the staged diff.
- Commit-msg checks the subject using the PR's Conventional Commit rules.
  Commitlint's standard local exceptions allow generated merge and fixup subjects.
  Commit bodies and attribution trailers are preserved.
- Pre-push runs affected Nx type checks, builds (including .NET analyzers)
  and unit tests with up to two
  concurrent tasks. It skips architecture, integration, E2E and Kubernetes
  test projects. Push the checked-out HEAD. Git supplies the destination tip
  for existing branches. On the first push of an `agent/*` branch, the hook
  looks for a single fetched `origin/integration/*` tip reachable from HEAD.
  When `origin/main` is available, the hook excludes tips already merged into
  it and falls back to it if there is no unique match. Without `origin/main`,
  a unique match still works. Otherwise, fetch `origin/main` or set `NX_BASE`.
  Other new branches default to `origin/main`. An explicit `NX_BASE` takes
  precedence on the first push. Tags and deletions skip these checks.

Run `bun run lefthook run pre-commit` to repeat the staged checks. Run applicable
tests before publication. Coverage measurements are optional. GitHub API file
writes skip local hooks. CI still scans history and validates the PR title.

## Additional gates and provenance

The Security and quality workflow validates Conventional Commit PR squash titles
(including on title edits), workflow syntax/shell scripts with Actionlint, and
workflow security with Zizmor. Inputs such as PR titles are passed as
environment data, never interpolated as shell code. External actions are pinned
to full commit SHAs. Actionlint and Gitleaks downloads are checksum-verified.

The Security and quality gate also requires Trivy configuration scanning
(high/critical findings), rendered local identity manifest checks and, on PRs,
Dependency Review (low and above). PRs and merge groups run manifest scans for
deployment, identity, scanner and security workflow changes. Empty diffs, pushes,
scheduled runs and manual runs retain the full manifest scan. The job reports
its scope to the gate even when no manifest work is needed.
Kubeconform caches downloaded schemas by kubectl version and rendered input.
Every selected scan validates the current manifest strictly, including on cache
hits. An unavailable uncached schema or invalid built-in resource fails the job.
The operator and Gateway API CRDs are explicitly skipped by this
schema check. The KIND E2E lane applies those real resources against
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
need all applicable checks and review. The advisory OpenSSF Scorecard job runs
only on pushes to `main` and the weekly schedule. It retains an Actions artifact
and publishes results to the Scorecard service for the README badge.
Only that job has OIDC token permission. Its score does not block the security gate.

See [supply-chain.md](supply-chain.md) for the Keycloak provenance boundary.

[ci-roadmap.md](ci-roadmap.md) records everything deliberately deferred, the trigger
for implementing it and the evidence needed to accept it.

## Stripe sandbox

Use **Actions ? Stripe sandbox ? Run workflow** on main. This optional
workflow does not run on pull requests, pushes, or merge groups. Configure
the `stripe-ci` GitHub environment to allow only the main branch and set
its secret `STRIPE_API_KEY` and variable `STRIPE_ACCOUNT_ID` (the `acct_`
identifier). Use a separate CI sandbox. Give its restricted key permission
to read account, balance, products and prices, create missing products and
prices, authorize Stripe CLI sessions, and create and expire Checkout sessions.

The workflow checks out the seeder and [shared development catalog](../../tools/stripe/catalog.json)
from main with read-only repository access. It checks the CI account ID and
test mode before writing, provisions all three prices, and reuses them on
later runs. It verifies listener authorization and creates and expires one
unpaid subscription Checkout session for the shared plan. It never submits
a payment. Use the assembled [Aspire stack](../development/local-development.md#optional-stripe-sandbox-with-aspire)
to verify webhook processing. Regular test jobs receive no Stripe key.
