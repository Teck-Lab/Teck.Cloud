# Orders Host

Follow the [service layout](../../../../../docs/service-structure.md#layout).
Follow `Http/GetCommerceOrder/` for FastEndpoints slices and generated versioned
documents. Keep requests and responses typed for [build-time JSON generation](../../../../../docs/service-structure.md#registration-and-source-generation).
Register the generated serializers once in OrdersHost. Declare Keycloak permissions
with `RequireProtectedResource` directly using [Keycloak](../../../../../docs/keycloak-authservices.md).
Follow [HTTP validation](../../../../../docs/validation.md#http-requests) and the
[error contract](../../../../../docs/dotnet-quality.md#erroror-at-the-http-boundary).
Use `Http/Common/` only for types consumed by multiple slices.
Use `Grpc/` for the internal eligibility endpoint, `Composition/` for transport
settings and `Workers/` for hosted processes. Keep listener addresses configurable.
Run the host with `--migrate` separately from normal startup.
