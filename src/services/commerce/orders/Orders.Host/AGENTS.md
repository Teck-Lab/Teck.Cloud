# Orders Host

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout)
and the generated registration rules in
[service structure](../../../../../docs/architecture/service-structure.md#registration-and-source-generation).
`AddOrdersServices` composes generated Application/Infrastructure registrations,
binds configuration and eagerly resolves the one immutable `CatalogSnapshot`
before ordinary readiness; migration and non-serving codegen paths do not resolve
that snapshot.
Follow `Http/GetCommerceOrder/` for FastEndpoints slices and generated versioned
documents. Keep requests and responses typed for [build-time JSON generation](../../../../../docs/architecture/service-structure.md#registration-and-source-generation).
Register the generated serializers once in OrdersHost. Declare Keycloak permissions
with `RequireProtectedResource` directly using [Keycloak](../../../../../docs/identity/keycloak-authservices.md).
Follow [validation boundaries](../../../../../docs/development/validation.md) and the
[error contract](../../../../../docs/development/dotnet-quality.md#erroror-at-the-http-boundary).
Keep Host validators transport-only and omit them when binding enforces shape.
Application validators own deterministic message rules and are discovered through
the shared Wolverine middleware. Eligible public business endpoints carry
`PublicOperationMetadata.Instance`; the Orders public problem contract owns
frozen field mapping and failure classification. Preserve listener isolation,
admission order, started responses, cancellation and Kestrel transport statuses,
and translate only Application validation failures to `InvalidArgument` at gRPC.
Use `Group<AdminCommerceGroup>()` or `Group<CustomerCommerceGroup>()` for public routes.
The group supplies the versioned path prefix and documentation audience. Keep
Keycloak policies on each endpoint. Keep private routes outside these prefixes.
Use `Http/Common/` only for types consumed by multiple slices.
Use `Grpc/` for the internal eligibility endpoint, `Composition/` for transport
settings and `Workers/` for hosted processes. Keep listener addresses configurable.
Run the host with `--migrate` separately from normal startup.

Follow [database migrations](../../../../../docs/development/database-migrations.md).
Scaffold from the write context. Never edit EF output or add migration SQL.
Wolverine provisions its storage during `--migrate`. Keep DDL out of normal startup.
