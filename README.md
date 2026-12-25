# Teck.Cloud

[![CI](https://github.com/Teck-Lab/Teck.Cloud/actions/workflows/ci.yml/badge.svg?branch=main&event=push)](https://github.com/Teck-Lab/Teck.Cloud/actions/workflows/ci.yml)
[![Security and quality](https://github.com/Teck-Lab/Teck.Cloud/actions/workflows/security.yml/badge.svg?branch=main&event=push)](https://github.com/Teck-Lab/Teck.Cloud/actions/workflows/security.yml)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/Teck-Lab/Teck.Cloud/badge)](https://scorecard.dev/viewer/?uri=github.com/Teck-Lab/Teck.Cloud)
[![C#](https://img.shields.io/badge/C%23-512BD4?logo=dotnet&logoColor=white)](src/services)
[![TypeScript](https://img.shields.io/badge/TypeScript-3178C6?logo=typescript&logoColor=white)](src/apps)
[![JavaScript](https://img.shields.io/badge/JavaScript-F7DF1E?logo=javascript&logoColor=black)](tools)

This Nx and Bun workspace contains the [Storefront and Admin web apps](docs/services/commerce/web.md),
the Keycloak theme, two YARP gateways and the Orders and Licensing services.
Follow the [Commerce HTTP contract](contracts/commerce/http/v1/edge-and-service-http.md)
from the gateways to Orders. Licensing communicates privately with Orders.
See [local Aspire and KIND setup](docs/development/local-development.md) for development
dependencies and [testing](docs/testing/strategy.md) for verification.

| Directory    | Responsibility                                                                     |
| ------------ | ---------------------------------------------------------------------------------- |
| src/apps     | Storefront, Admin and the Keycloak theme                                           |
| src/services | Backend services grouped by domain, including gateways                             |
| src/packages | Reusable TypeScript workspace packages                                             |
| src/shared   | Focused shared .NET libraries                                                      |
| src/aspire   | AppHost composition and service defaults                                           |
| tests        | Unit/integration/architecture and assembled E2E projects                           |
| deployment   | Application base manifests and environment overlays                                |
| docs         | [Documentation by topic](docs/README.md)                                           |
| contracts    | [Versioned APIs, messages and test fixtures](contracts/README.md)                  |
| templates    | [Generate a .NET service or vertical slice](docs/development/service-templates.md) |
| tools        | Repository tooling added when needed                                               |

See [architecture](docs/architecture/overview.md), [service structure](docs/architecture/service-structure.md),
[shared foundation](docs/shared-kernel/foundation.md), [multi-tenancy](docs/architecture/multi-tenancy.md), [events and communication](docs/architecture/messaging.md), [testing](docs/testing/strategy.md), [.NET build quality](docs/development/dotnet-quality.md), and
[CI and releases](docs/delivery/ci.md).

## Toolchain and commands

Use the Node version in [.node-version](.node-version), the Bun, Nx and TypeScript
versions in [package.json](package.json) and the .NET SDK in [global.json](global.json).
.NET allows newer patches within the selected SDK feature band.

Install with `bun install --frozen-lockfile`. For local Git commits, install
[Gitleaks](https://github.com/gitleaks/gitleaks/releases) on PATH and run
`bun run hooks:install` once per clone. Rerun it to pick up the pre-push hook.
Workflow edits require actionlint and Terraform edits require the Terraform CLI.
See [local checks](docs/delivery/ci.md#local-commit-checks).
Run bun run check for workspace
format/lint checks and bun run projects to inspect Nx projects. After adding
projects or starting a fresh checkout, `dotnet restore Teck.Cloud.slnx --locked-mode` prepares .NET dependencies before Nx
builds. bun run build and bun run test run existing targets, not placeholder tests.

Bun workspaces cover `src/apps/*` and `src/packages/*`. Packages declare `workspace:*`
dependencies. C# projects use NuGet and ProjectReference. Register new .NET projects
in the solution. The web apps use Next.js. The shared React Native controls live
in `src/packages/ui-native`. A mobile application and test runner are still pending.

Security automation, Keycloak image provenance and the SLSA Build L3 target are described in
[supply-chain security](docs/delivery/supply-chain.md). The [CI roadmap](docs/delivery/ci-roadmap.md)
records GitHub activation steps and application-dependent work still to implement.

Report vulnerabilities privately using the [security policy](SECURITY.md).
Teck.Cloud is available under the [MIT License](LICENSE). Third-party components
retain their own licenses and notices.

Agent guidance starts at [AGENTS.md](AGENTS.md) and is scoped by source layer and
test lane. See the [instruction map](docs/development/agent-instructions.md) when extending it.
