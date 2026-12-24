# Orders Host

Follow the [service layout](../../../../../docs/service-structure.md#layout).
Follow `Http/GetCommerceOrder/` for FastEndpoints slices and generated versioned
documents. Declare Keycloak permissions with `RequireProtectedResource` directly.
Use `Grpc/` for the internal eligibility endpoint, `Composition/` for transport
settings and `Workers/` for hosted processes. Keep listener addresses configurable.
Run the host with `--migrate` separately from normal startup.
