# Teck.Cloud documentation

Start with [local development](development/local-development.md) to run the stack.
For a new feature, choose the [service](architecture/service-structure.md) or
[frontend](architecture/frontend-structure.md) layout, then check the
[versioned contracts](../contracts/README.md) that consumers depend on.

| Area          | Guides                                                                                                                                                                                                                                                                                           |
| ------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Architecture  | [Overview and Nx](architecture/overview.md) · [Services](architecture/service-structure.md) · [Frontends](architecture/frontend-structure.md) · [Messaging](architecture/messaging.md) · [Multi-tenancy](architecture/multi-tenancy.md) · [Query specifications](architecture/specifications.md) |
| Development   | [Local setup](development/local-development.md) · [Database migrations](development/database-migrations.md) · [Service templates](development/service-templates.md) · [.NET packages and build quality](development/dotnet-quality.md) · [Validation and errors](development/validation.md) · [Agent instructions](development/agent-instructions.md) |
| Commerce      | [Request flow and ownership](services/commerce/overview.md) · [Web authentication](services/commerce/web.md)                                                                                                                                                                                     |
| Shared kernel | [Foundation](shared-kernel/foundation.md) · [Runtime](shared-kernel/runtime.md) · [Caching](shared-kernel/caching.md)                                                                                                                                                                            |
| Identity      | [Keycloak and authorization](identity/keycloak-authservices.md) · [Tenancy](identity/tenancy.md) · [Staff grants](identity/staff-grants.md) · [Events](identity/events.md) · [MFA](identity/mfa.md)                                                                                              |
| Testing       | [Strategy](testing/strategy.md) · [Tooling](testing/tooling.md) · [Coverage](testing/coverage.md)                                                                                                                                                                                                |
| Platform      | [KIND](platform/kind.md) · [Redis Sentinel](platform/redis-sentinel.md) · [Health](platform/health.md) · [Observability](platform/observability.md) · [Redaction example](examples/observability/README.md)                                                                                      |
| Delivery      | [CI and local checks](delivery/ci.md) · [Supply chain](delivery/supply-chain.md) · [CI roadmap](delivery/ci-roadmap.md)                                                                                                                                                                          |

The [archive](archive/) preserves earlier plans and migration notes. Use the guides
above for current conventions.
