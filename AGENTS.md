# Teck.Cloud

Nx + Bun monorepo for .NET services, Next.js and React Native.

## Read only the relevant guidance

Read this file, then the AGENTS.md files on the path to the files you will change.
Parent instructions still apply. Follow linked documents for the responsibility
being changed; do not load every sibling instruction file or the entire docs tree.
When work crosses a boundary, read the instructions for that boundary too.
Before designing tests, read the relevant tests guidance below.

| Working area                                | Scoped instructions                                                                            |
| ------------------------------------------- | ---------------------------------------------------------------------------------------------- |
| Service slices, endpoints and domain models | [services](src/services/AGENTS.md) and [layout](docs/architecture/service-structure.md#layout) |
| YARP routes and gateway operations          | [gateways](src/services/gateway/AGENTS.md)                                                     |
| Database schema changes                     | [Generate EF migrations and provision Wolverine](docs/development/database-migrations.md)      |
| Validation and public problems              | [Validation boundaries and failure translation](docs/development/validation.md)                |
| Versioned API, RPC and event contracts      | [contracts](contracts/AGENTS.md)                                                               |
| Shared .NET contracts and adapters          | [shared](src/shared/AGENTS.md), then the project's AGENTS.md                                   |
| Web/mobile applications                     | [apps](src/apps/AGENTS.md)                                                                     |
| Shared TypeScript packages                  | [packages](src/packages/AGENTS.md)                                                             |
| Local stack and AppHost                     | [Aspire](src/aspire/AGENTS.md)                                                                 |
| Unit/integration/architecture/E2E           | [tests](tests/AGENTS.md), then the test lane's AGENTS.md                                       |
| Kubernetes manifests                        | [deployment](deployment/AGENTS.md)                                                             |
| GitHub workflows and dependency automation  | [GitHub](.github/AGENTS.md)                                                                    |
| Repository scripts and coverage tooling     | [tools](tools/AGENTS.md)                                                                       |
| Documentation and instruction maintenance   | [docs](docs/AGENTS.md) and [index](docs/README.md)                                             |

## Repository-wide rules

- Keep application logic in C# and data access in EF Core. Before introducing
  handwritten application SQL, custom database functions, procedures, views
  or triggers, document why EF Core cannot meet the requirement and obtain
  [explicit human owner approval](docs/development/database-migrations.md#database-logic-exceptions).
- EF Core migrations, designers and snapshots must be untouched output from
  `dotnet ef migrations add`. Never write or edit them by hand, add custom SQL,
  or accept such changes in review. Fix the model and regenerate. Follow the
  [migration guide](docs/development/database-migrations.md) over generic skills.

- For a new stateful service, HTTP slice, command or query, use the
  [repository templates](docs/development/service-templates.md) where applicable.
  Adapt the result to the approved contract and test the behavior before delivery.

- Keep the src/apps, services, packages, shared and aspire boundaries. For layout
  or project-graph changes, read [architecture](docs/architecture/overview.md). Do not
  create empty business projects or copy old service inventories.
- Bun owns JS dependencies and bun.lock. Keep Nx plugins aligned; use repository
  scripts and native language toolchains. Add actual project/runtime/codegen
  dependency edges; affected selection must include transitive consumers.
- Before adding a helper or dependency, check the selected framework and the
  [package guidance](docs/development/dotnet-quality.md#packages-and-source-generators).
  Prefer the supported framework API when it meets the contract.
- .NET package versions belong in [Directory.Packages.props](Directory.Packages.props). Warnings are errors in source
  and tests. For C# or build-policy changes, read [quality](docs/development/dotnet-quality.md);
  do not weaken analyzers or remove generated compilation inputs. Run
  bun run verify:dotnet-policy after changing packages, analyzers or C# policy.
- Tenant-owned work requires validated scope; no default-tenant or global fallback.
  Never commit credentials, expose secrets in telemetry, or bypass ownership/auth.
- Before asserting existing behavior, trace inherited contracts, callers,
  registrations and tests. Use [the verification gate](docs/development/agent-instructions.md#verify-a-contract-before-claiming-it-works)
  for foundation changes.
- For substantive behavior changes, use the [OpenSpec project guidance](openspec/config.yaml)
  to plan contracts and feasible verification before implementation. Confirm a
  proposed CI or runtime check can access its target artifact; CI-built images
  are not registry images unless a publication step supplies a digest.
- Iterate on UI inside the same change. Revisit only material changes to approved
  requirements or constraints. Follow the [OpenSpec lifecycle](docs/development/agent-instructions.md#openspec-lifecycle)
  for task tracking, verification and archiving.
- Runtime agent roles and orchestration skills belong in the host/plugin.
  Maintain these scoped rules using [the instruction map](docs/development/agent-instructions.md).

## Agent verification

- Locally and on remote workers, run only affected unit, service integration
  and frontend unit/component tests. Select [focused Nx targets](tests/AGENTS.md)
  against the actual target branch. Keep required builds, lint, formatting,
  security and Git hooks. Run local contract and OpenSpec checks when their
  inputs or tooling change or when explicitly required. CI retains its own
  selection. For a compatible manifest and lockfile fix follow
  [dependency repairs](docs/delivery/ci.md#dependency-repairs).
- Start RED/GREEN at the [smallest real boundary](docs/testing/strategy.md).
  Add or update tests for behavior that requires assembled or deployed proof.
  Leave other suites to [CI](docs/delivery/ci.md), including architecture,
  tooling, Aspire and Playwright E2E, Kubernetes/KIND and sandbox tests.
  Run those outside CI only on explicit user request. Multica previews remain
  available for interactive UI review independently of automated tests.
- Report local results separately from CI evidence for the same revision.
  Flag pending, skipped, manual or unselected checks as unverified. Never weaken
  assertions or treat an empty selection as a pass. [Coverage](docs/testing/coverage.md)
  is optional.

## Git and GitHub publication

- **Multica agents** use `teck-agent[bot]` on both local and remote runtimes.
  Never use personal credentials or fall back to a developer's GitHub login.
  The [assigned child writer](docs/delivery/ci.md#integration-pr-ownership)
  handles preview, requests independent review and fixes CI failures.
  Use Multica managed Git only for an assigned child branch targeting the
  recorded integration branch when branch rules permit. Use GitHub App MCP for
  PRs, parent and standalone publication, and approved child squash merges at
  the reviewed SHA. Follow the [integration branch rules](docs/delivery/ci.md#integration-branches)
  for squash auto-merge while CI runs. For Product delivery, only assigned
  Coordination may enqueue an accepted final or standalone PR to `main`
  through GitHub App MCP. Require independent approval on the exact head,
  passing required checks and no outstanding hold. Within approved scope
  no additional human approval is needed. Let Multica complete the issue
  when all linked PRs merge.
  Use [Teck.Cloud Project #6](https://github.com/orgs/Teck-Lab/projects/6)
  (`PVT_kwDODGBztc4Bvs2r`) for Product Area and Sprint assignments.
- **Local assistants outside Multica** may sign commits with the developer's
  local Git identity and publish using Git and `gh` only when the developer
  explicitly authorizes publication for the task. An existing login alone
  grants no permission.
- **Human developers** use their own Git and GitHub accounts as usual.

Within approved scope, routine corrections and target sync do not require
another plan approval. A newer `main` alone does not invalidate review.
For a confirmed Product ancestry conflict, follow
[final PR recovery](docs/delivery/ci.md#final-pr-recovery) on the same issue.
An equivalent replacement PR needs fresh review and CI, no new plan or sign-off.
Independent reviewers with an assigned GitHub review identity submit their
[PR verdict](docs/delivery/ci.md#independent-pr-reviews) on the reviewed commit.
Never use the publisher's identity to approve its own work.
Preserve explicit pins and holds. Renew review and required checks for a new
PR head or a different target branch. Follow the [merge queue](docs/delivery/ci.md#merge-queue)
for final PRs to `main`.

Everyone follows Conventional Commits, [local checks](docs/delivery/ci.md#local-commit-checks),
branch protections and required CI. Link each PR to its owning issue. Before
merging, confirm acceptance, the live target, the reviewed head and passing
required checks. Leave signature enforcement to GitHub branch rules. Skip
routine landing, actor and signature checks. Resolve uncertain write results
before retrying.
