# Versioned contracts

Each domain owns its wire formats and examples. The path is
`contracts/<domain>/<transport>/<version>/`. An HTTP version can stay stable
while an internal RPC evolves independently.

| Domain                                                 | HTTP                                                  | Internal RPC                                                           | Events                                     | Examples                                      |
| ------------------------------------------------------ | ----------------------------------------------------- | ---------------------------------------------------------------------- | ------------------------------------------ | --------------------------------------------- |
| [Commerce](commerce/README.md)                         | [Customer and admin v1](commerce/http/v1/)            | [Active v2](commerce/grpc/v2/) · [Compatibility v1](commerce/grpc/v1/) | [License events](commerce/events/v1/)      | [Fixtures](commerce/examples/v1/)             |
| [Dedicated PostgreSQL](dedicated-postgresql/README.md) | [Draft v1](dedicated-postgresql/http/v1/openapi.yaml) | —                                                                      | [SignalR](dedicated-postgresql/events/v1/) | [Fixtures](dedicated-postgresql/examples/v1/) |

The Commerce web clients use the checked-in gateway contracts. FastEndpoints
generates the running services' OpenAPI documents. See the
[edge and service agreement](commerce/http/v1/edge-and-service-http.md) for
how their operations relate.

## Verify from the repository root

Install the pinned tools with `bun install --frozen-lockfile`. Use the same command
as CI for changed contracts, including local edits:

```sh
bun run verify:contracts
```

- `bun run verify:contracts:lint` checks affected OpenAPI definitions and inline
  examples with Redocly, Protobuf with Buf, and event fixtures with Ajv (2020-12).
  The fixture schemas map scenario fields to the existing wire schemas by ID.
- `bun run verify:contracts:breaking` compares affected published HTTP files
  (oasdiff) and gRPC modules (Buf FILE) with Git. Fetch `origin/main` for local
  branch comparisons. CI supplies `NX_BASE` and `NX_HEAD` and checks out the
  revision to validate. To compare a different local baseline, set `NX_BASE`
  to the baseline commit. A new contract has no previous version to compare.
- `bun run verify:contracts:all` runs all checks across all five projects.

When adding a version, declare its published files and fixture inputs in the
transport's `project.json`. Keep candidate HTTP files out of the published
comparison until release. Add actual consumer inputs to their Nx projects.

The affected and full commands include `contract-test`. These transport tests
exercise business rules such as licensed order history and SignalR recovery.
Commerce gRPC also builds an isolated .NET harness and reads the compiled
descriptors. The breaking-change target compares HTTP and gRPC only. Event
tests check the supported payloads and protocol invariants.

The Git empty tree supplied by CI on the first run has no earlier module for
Buf to compare. Lint, builds and domain tests still run. A missing baseline
ref is an error.

Check generated clients independently with the existing commands.

```sh
node tools/generate-commerce-api.mjs --app storefront --check
node tools/generate-commerce-api.mjs --app admin --check
```

The [documentation index](../docs/README.md) covers implementation, architecture
and testing.
