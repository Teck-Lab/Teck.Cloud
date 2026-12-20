# Coverage enforcement

`bun run coverage` builds Release and runs all .NET unit and integration projects
with coverlet.MTP. Two workers take independent projects from the same queue.
Each uses its own binaries and report directory. Both workers must finish
successfully before the reports are merged. CI merges line/branch hits across suites instead of averaging
percentages or adding duplicated lines. Scope is discovered from every source
project under `src/shared` and `src/services`; a new uninstrumented assembly fails.
Third-party assemblies, test fixtures and AppHost orchestration are outside that
business-code metric. Aspire and Kubernetes have separate behavioral E2E checks.
No source-file or branch exclusions are added to obtain a passing number.

The measured per-assembly baseline is `tools/coverage-baseline.json`. Both line
and branch coverage must not decline. On CI, the committed baseline is also
compared with the Nx base revision, preventing a PR from lowering the baseline
to conceal a regression. An intentionally removed assembly requires an explicit
policy migration, rather than disappearing silently from measurement.

Before measurement the runner restores the solution in locked mode, then builds
Release with `--no-restore`. Use `bun run coverage:incremental --no-restore`
only after a successful locked restore of the same inputs in the same checkout.
The current hosted workflow does not pass this flag, so the runner performs its own locked restore.
Report-only validation skips both steps.

Restore and build stream timestamped output into private local logs under
`.artifacts/build-diagnostics`. Keep them out of published artifacts. After two
quiet minutes the runner samples the process group on Linux. After another three
minutes without output or meaningful CPU or I/O progress it stops the group.
Other platforms use output silence. One isolated retry with
`--disable-build-servers` is allowed across both stages following a stall.
Each attempt has a 30-minute upper bound. Cancellation, cleanup failures,
normal command failures and test failures do not trigger this retry.

When coverage improves, run `bun run coverage:update` and include the increased
baseline. The update command itself refuses decreases. Values are truncated to
three decimal percentage points to avoid insignificant formatting differences.
New code must bring appropriate tests; this gate is a ratchet, not a claim that
the initial shared libraries already have ideal coverage. Feature-specific
acceptance and meaningful assertions remain necessary.

Reports and the merged summary go to `.artifacts/coverage`, uploaded by CI.
The full measurement deliberately runs even though normal builds/E2E use Nx
selection: comparing affected-only coverage against a full baseline is invalid.
For repeated local prepublication checks, `bun run coverage:incremental` caches
each successful test project's raw report in `~/.cache/teck-cloud-coverage-reports`.
It reruns projects whose tests, transitive .NET project references, measured source,
shared fixtures or build inputs changed, then merges fresh and reused reports before
applying the same full baseline. A missing, invalid or unreadable cache entry reruns
that test project. The first run still executes every project.
Set `TECK_COVERAGE_CACHE_DIR` to change the local cache path.

CI uses incremental measurement only for PRs targeting `integration/*`. When
coverage is selected for a PR targeting main, CI runs all unit and integration
projects and names the report artifact with the PR number and tested Git tree.

On a push to main, CI looks up the merged same-repository PR and a successful
`ci.yml` pull request run for its final head. Only the exact artifact for that PR
and merged tree qualifies, including after a squash merge. CI discards the PR
summary and runs `node tools/coverage.mjs --reports-only --seed-cache` to merge
the raw reports again and check the committed and previous main baselines.
The validated reports seed the per-project cache for child PRs.

Direct pushes, changed trees, missing or expired artifacts, lookup failures and
invalid reports fall back to `bun run coverage --seed-cache` on main. Manual runs
always execute fresh tests when coverage is selected. E2E selection is independent.

For a structural refactor, compare full measurements on both revisions and identify
removed statements and remaining untested behavior. Document any proposed policy
migration for explicit review separately. A routine update cannot lower a baseline.

The shared web controls use Bun for component coverage. Run `bun run nx run ui:test`
and inspect `.artifacts/coverage-ui/lcov.info` in the fast job artifact. Keep these
measurements separate from .NET assembly percentages.

`bun run test:tooling` exercises report merging and rejection of missing assemblies,
line regressions and branch regressions. Do not change measurement scope, build
configuration or test selection between baseline and candidate comparisons.
