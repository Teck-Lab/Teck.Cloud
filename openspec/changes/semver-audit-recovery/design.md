# Design

## Baseline

`main` at `cf780dcb8a38445141a699c9e00b82882114112b`, Commerce integration at `5671023cb69a64302834317f3b56edac5fddfa9c`, and PR #77 head `a6fbfa98a6a4cdeeaf5718ac0b273df0b543185e` share the same root `package.json` and `bun.lock`. The lock contains one resolved `semver@7.8.5` and seven nested `semver@6.3.2` entries. Nx `24.1.0-beta.2` declares the affected 7.x version exactly; the other 7.x consumers use ranges. The 6.x entries are already patched. Dependabot PR #18 leaves an affected 7.x resolution. The [failed dependency job](https://github.com/Teck-Lab/Teck.Cloud/actions/runs/49888834727/job/153744263319) establishes the inherited failure; do not retry that candidate.

## Decisions

- Add `"semver@7": "7.8.6"` to root `package.json` under `overrides`, retaining the existing `minimatch` override and aligned Nx family pins. Use pinned Bun `1.4.1` and `bun install --lockfile-only`. Expect lockfile version 3 for the scoped override; do not cross major, hand-edit the lock, upgrade Nx, or change audit policy. Nx's declared dependency metadata may remain `7.8.5`; prove the resolved graph and the installed dependency. Stop without publication if pinned Bun still resolves an affected version or regenerates unrelated package resolutions.
- Deliver the reviewed standalone PR to `main` on `integration/teccl-52-semver-audit-recovery`, then carry only the `package.json` and `bun.lock` delta from the main landing to `integration/teccl-10-commerce` via `integration/teccl-52-semver-commerce-sync`. If target preimages match, carry exact landed blobs. Otherwise add the same override and regenerate on the target with pinned Bun, retaining compatible unrelated drift. A competing override, incompatible inputs, or unexplained resolution churn goes back to Plan Review. No wholesale main merge; no OpenSpec files in the sync delta. If the exact patch already landed on the target, use that revision and matching evidence rather than opening a no-op PR.
- Preserve the existing roles: the tooling owner prepares the standalone candidate after both Product delivery gates and Sprint 1 confirmation; Coordination owns Commerce sync and assembled verification; Hopper reviews exact candidates; the project lead performs reviewed GitHub squash merges. Use the existing GitHub App route for standalone writes. Keep auto-completion off and use `Refs #78` on both PRs. Neither landing alone closes #78.

## Verification plan

### Criterion 1: patched default-branch candidate

The implementer verifies the clean managed candidate locally from the repository root with Node `24.18.0`, Bun `1.4.1` and registry access, using the managed pinned-toolchain skill if needed. Run `bun install --frozen-lockfile` and ensure it leaves the manifest and lock bytes unchanged. The original lock's 7.8.5 row is the known negative; exact positive commands are:

```bash
bun -e 'const p = Bun.JSONC.parse(await Bun.file("bun.lock").text()).packages; const rows = Object.entries(p).filter(([, v]) => v[0].startsWith("semver@")); for (const [k,v] of rows) console.log(`${k} ${v[0]}`); if (!rows.some(([,v])=>v[0]==="semver@7.8.6") || rows.filter(([,v])=>v[0]==="semver@6.3.2").length!==7 || rows.some(([,v])=>!["semver@7.8.6","semver@6.3.2"].includes(v[0]))) process.exit(1);'
node -e 'const {createRequire}=require("node:module"); const fromNx=createRequire(require.resolve("nx/package.json")); const v=fromNx("semver/package.json").version; console.log(v); if (v!=="7.8.6") process.exit(1);'
```

Require Nx to load 7.8.6 and all seven old 6.3.2 rows to remain unchanged; compare other package resolutions to the exact base. Run the default managed coverage preflight when required for publication, never `--web` for build inputs. No new regression script: the existing continuous audit detects affected versions, and this one-off proof detects wrong-major churn and incorrect installed resolution.

Before merge the delivery owner reads the GitHub App Actions job logs and checks on the actual PR checkout merge SHA/tree. Both `Affected checks` and `Security and quality gate` must succeed; `Build and fast checks` runs `bun run sync:check`, `bun run test:tooling` and affected checks, and `Dependencies and secrets` runs frozen install, `bun run security:audit` (forced locked NuGet and Bun), and the unchanged history scan. Expect both audits to pass and no advisory in `security-audits/bun.json` or the matching audit log. Runner prerequisites are the repository-pinned tools, including .NET SDK `10.0.401` with latest-patch roll-forward, feeds and existing CI fixtures. `docs/ci.md`, `docs/testing.md` and `tools/ci-scope.mjs` retain selected coverage and lanes. No new browser, cluster, live fixture or published image proof is needed. Read live rules and head/base immediately before merge: main requires signed squash PRs, strict up-to-date checks and native CodeQL eligibility. Record main landing SHA, blobs and existing push-main CI for that exact SHA; no manual duplicate suite.

### Criterion 2: landed Commerce sync and current PR #77

Coordination repeats the one-off resolution proof on the sync candidate, uses the sync PR's existing hosted audits and aggregates, then records tested checkout SHA/tree and landed integration SHA/blobs. Reuse passing PR CI only when the landed tree and relevant inputs match. Stop before merge on materially changed input; if discovered after merge, run `bun install --frozen-lockfile && bun run security:audit && bun run test:tooling` on the landed tree and keep any uncovered hosted gate pending. Neither existing workflow has an integration push trigger.

For #77, read the current PR head `H` via MCP and base `B` and merge ref `M` with `git ls-remote origin refs/heads/integration/teccl-10-commerce refs/pull/77/head refs/pull/77/merge`. In an exact managed checkout verify `git show -s --format='%H %P %T' "$M"` has parents `B H` and patched manifest/lock blobs. Record fresh native #77 run URLs, checkout SHA/tree from logs, `Affected checks`, `Security and quality gate`, and the actual `Dependencies and secrets` audit outcome for those inputs. The sync PR and stale #77 runs cannot prove this.

A base-only push does not emit `synchronize`. CI listens to `opened`, `synchronize`, `reopened`; Security and quality also listens to `edited`, so editing metadata is not evidence for both. If a separate authorized #77 event provides the required runs, use them. Otherwise run `bun install --frozen-lockfile && bun run security:audit` on the assembled `M` with pinned Node/Bun/.NET and NuGet/npm feed/advisory access; that is interim locked-runtime proof only. Retain the successful landings and leave native #77 evidence and issue completion pending. Default: no write to #77. If no qualifying native event is available, only a separate project-lead authorization could permit Coordination one close/reopen with unchanged head/base/patch; the issue must remain pending without that authorization or qualifying evidence. Never re-run the original failing run, change PR #77's base/head, or publish a substitute check.

## Recovery

On unexpected resolution or conflict, stop the affected write and report the exact input and output to Plan Review. After a landing regression, stop downstream adoption and use a reviewed correction rather than reverting to a vulnerable lock or weakening a gate. Keep other independently authorized Commerce preparation runnable. No migration or deployment is part of the change.
