# Versioned contracts

Each domain owns its wire formats and examples. The path is
`contracts/<domain>/<transport>/<version>/`. An HTTP version can stay stable
while an internal RPC evolves independently. Worker Capacity's approved K1
kickoff contract remains at its existing `docs/contracts/worker-capacity/v1/`
path.

| Domain                                                            | HTTP                                                                      | Internal RPC                                                           | Events                                     | Examples                                          |
| ----------------------------------------------------------------- | ------------------------------------------------------------------------- | ---------------------------------------------------------------------- | ------------------------------------------ | ------------------------------------------------- |
| [Commerce](commerce/README.md)                                    | [Customer and admin v1](commerce/http/v1/)                                | [Active v2](commerce/grpc/v2/) · [Compatibility v1](commerce/grpc/v1/) | [License events](commerce/events/v1/)      | [Fixtures](commerce/examples/v1/)                 |
| [Dedicated PostgreSQL](dedicated-postgresql/README.md)            | [Draft v1](dedicated-postgresql/http/v1/openapi.yaml)                     | —                                                                      | [SignalR](dedicated-postgresql/events/v1/) | [Fixtures](dedicated-postgresql/examples/v1/)     |
| [Worker Capacity](../docs/contracts/worker-capacity/v1/README.md) | [Lease and handoff v1](../docs/contracts/worker-capacity/v1/openapi.yaml) | —                                                                      | —                                          | [Fixtures](../docs/contracts/worker-capacity/v1/) |

The Commerce web clients use the checked-in gateway contracts. FastEndpoints
generates the running services' OpenAPI documents. See the
[edge and service agreement](commerce/http/v1/edge-and-service-http.md) for
how their operations relate.

## Verify from the repository root

```sh
node tools/verify-commerce-contract.mjs
node tools/generate-commerce-api.mjs --app storefront --check
node tools/generate-commerce-api.mjs --app admin --check
dotnet build contracts/commerce/grpc/v1/Commerce.Contract.Protos.csproj -p:RestoreLockedMode=true
bun run verify:dedicated-postgresql-contract
node tools/verify-worker-capacity-contract.mjs
```

The [documentation index](../docs/README.md) covers implementation, architecture
and testing.
