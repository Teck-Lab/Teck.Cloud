# Teck.Cloud

[![CI](https://img.shields.io/github/actions/workflow/status/Teck-Lab/Teck.Cloud/ci.yml?branch=main&event=push&style=for-the-badge&label=CI&logo=githubactions)](https://github.com/Teck-Lab/Teck.Cloud/actions/workflows/ci.yml)
[![Security and quality](https://img.shields.io/github/actions/workflow/status/Teck-Lab/Teck.Cloud/security.yml?branch=main&event=push&style=for-the-badge&label=Security%20and%20quality&logo=githubactions)](https://github.com/Teck-Lab/Teck.Cloud/actions/workflows/security.yml)
[![OpenSSF Scorecard](https://img.shields.io/ossf-scorecard/github.com/Teck-Lab/Teck.Cloud?style=for-the-badge&label=OpenSSF%20Scorecard)](https://scorecard.dev/viewer/?uri=github.com/Teck-Lab/Teck.Cloud)

[![C#](https://img.shields.io/badge/C%23-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](src/services)
[![TypeScript](https://img.shields.io/badge/TypeScript-007ACC?style=for-the-badge&logo=typescript&logoColor=white)](src/apps)
[![JavaScript](https://img.shields.io/badge/JavaScript-323330?style=for-the-badge&logo=javascript&logoColor=F7DF1E)](tools)
[![Bun](https://img.shields.io/badge/Bun-000000?style=for-the-badge&logo=bun&logoColor=white)](package.json)
[![Nx](https://img.shields.io/badge/Nx-143055?style=for-the-badge&logo=nx&logoColor=white)](docs/delivery/ci.md)
[![Next.js](https://img.shields.io/badge/Next.js-000000?style=for-the-badge&logo=nextdotjs&logoColor=white)](docs/services/commerce/web.md)

This Nx and Bun workspace contains the [Storefront and Admin web apps](docs/services/commerce/web.md),
the Keycloak theme, two YARP gateways and the Orders and Licensing services.
Follow the [Commerce HTTP contract](contracts/commerce/http/v1/edge-and-service-http.md)
from the gateways to Orders. Licensing communicates privately with Orders.
See [local Aspire and KIND setup](docs/development/local-development.md) for development
dependencies and [testing](docs/testing/strategy.md) for verification.

## Quick start

### Prerequisites

Install the repository-pinned toolchain:

- **Node** from [.node-version](.node-version) (24.18.0).
- **Bun** from the `packageManager` pin in [package.json](package.json) (`bun@1.4.1`; its
  supported `engines` range is `>=1.4.1 <2`).
- **.NET SDK** from [global.json](global.json) (11.0.101, rolling forward to `latestPatch`).

Before starting the default development profile, you also need:

- A running **Docker** or **Podman** container engine on a working local connection, signed in
  to `dhi.io` with pull access. Set `ASPIRE_CONTAINER_RUNTIME=podman` to select Podman; it
  defaults to `docker`. See [local Aspire and KIND setup](docs/development/local-development.md).
- A non-loopback IPv4 address, or a DNS name that resolves to a usable IPv4 address, for
  **Redis Sentinel** that is reachable from both host processes and containers, set as
  `Parameters:redis-advertised-host` in AppHost user secrets or configuration. Loopback,
  wildcard, URL, `host:port` and IPv6-only values are rejected. See
  [Sentinel networking](docs/platform/redis-sentinel.md).
- A working local **HTTPS development certificate** for the default `https` launch profile
  valid for `127.0.0.1` (`dotnet dev-certs https --trust`).

Gitleaks and Git hooks are for contributors making commits, not prerequisites to start the
app; see [local commit checks](docs/delivery/ci.md#local-commit-checks).

### Start the local stack

From the repository root:

1. Install the locked JavaScript dependencies and restore the .NET packages:

   ```bash
   bun install --frozen-lockfile
   dotnet restore Teck.Cloud.slnx --locked-mode
   ```

2. If you use Podman, select it with `export ASPIRE_CONTAINER_RUNTIME=podman` (Docker is the
   default). Configure the reachable Redis Sentinel address once through AppHost user secrets:

   ```bash
   dotnet user-secrets set "Parameters:redis-advertised-host" "<reachable-host-or-ip>" \
     --project src/aspire/Teck.Cloud.AppHost/Teck.Cloud.AppHost.csproj
   ```

3. Start the default development profile:

   ```bash
   bun run dev
   ```

   Open the authenticated Aspire dashboard with the `Dashboard:` sign-in URL printed by
   `bun run dev`; it contains a session token, so do not share or commit it. The bare
   <https://localhost:17000> URL redirects to sign-in. Open **storefront** and **admin** in the dashboard.
   Both apps run with their gateways, Orders, Licensing, PostgreSQL, RabbitMQ, Keycloak,
   Redis Sentinel and a simulated checkout. See the [sign-in and MFA guide](docs/development/local-development.md#try-the-commerce-stack).
   Staff sign in with a password locally. Use `bun run dev:mfa` to test authenticator enrollment and step-up.
   Use `bun run dev:infra` for dependencies only or `bun run dev:kind` for the Kubernetes
   cluster. Stopping the AppHost removes the Commerce containers and local data. See
   [local Aspire and KIND setup](docs/development/local-development.md) for profiles, KIND,
   optional tooling and troubleshooting.

## Repository layout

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

The [quick start](#quick-start) uses the toolchain versions pinned in [.node-version](.node-version),
[package.json](package.json) and [global.json](global.json); .NET allows newer patches within
the selected SDK feature band. After dependency changes or in a fresh checkout, run
`bun install --frozen-lockfile` and `dotnet restore Teck.Cloud.slnx --locked-mode`.

For local Git commits, install [Gitleaks](https://github.com/gitleaks/gitleaks/releases) on
PATH and run `bun run hooks:install` once per clone. Rerun it to pick up the pre-push hook.
Workflow edits require actionlint and Terraform edits require the Terraform CLI. See
[local checks](docs/delivery/ci.md#local-commit-checks).

Run `bun run check` for workspace format/lint checks and `bun run projects` to inspect Nx
projects. `bun run build` and `bun run test` run existing targets, not placeholder tests. See
[local Aspire and KIND setup](docs/development/local-development.md) for local profiles, KIND,
optional tooling and troubleshooting, and [testing](docs/testing/strategy.md) for test lanes.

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
