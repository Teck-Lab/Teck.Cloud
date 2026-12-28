# Orders Host

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout).
Follow `Http/GetCommerceOrder/` for FastEndpoints slices and generated versioned
documents. Keep requests and responses typed for [build-time JSON generation](../../../../../docs/architecture/service-structure.md#registration-and-source-generation).
Register the generated serializers once in OrdersHost. Declare Keycloak permissions
with `RequireProtectedResource` directly using [Keycloak](../../../../../docs/identity/keycloak-authservices.md).
Follow [HTTP validation](../../../../../docs/development/validation.md#http-requests) and the
[error contract](../../../../../docs/development/dotnet-quality.md#erroror-at-the-http-boundary).
Use `Http/Common/` only for types consumed by multiple slices.
Use `Grpc/` for the internal eligibility endpoint, `Composition/` for transport
settings and `Workers/` for hosted processes. Keep listener addresses configurable.
Run the host with `--migrate` separately from normal startup.

Follow [database migrations](../../../../../docs/development/database-migrations.md).
Scaffold EF changes from the write context. Let Wolverine provision its own
storage during `--migrate`. Keep DDL out of normal startup.
