# Licensing Host

Follow the [service layout](../../../../../docs/architecture/service-structure.md#layout) and
[Keycloak composition](../../../../../docs/identity/keycloak-authservices.md).

- `LicensingHost.Build(string[] args)` returns the composed `WebApplication`; the
  separate `Program` process runs it unless `--migrate` is selected. Build opens no database and starts no
  broker. `Build(string[], Action<IServiceCollection>)` exists only for test clock
  overrides.
- Handle `GetCurrentLicense` and `VerifyLicense` in `Grpc/`. The configured
  private listener also serves the generated OpenAPI document. Keep health
  endpoints separate and expose no browser business routes. Transport settings
  belong in `Composition/`.
- Auth/tenant: `CommerceAuth.AddCommerceLicensingServiceAuth` validates the
  private `commerce-licensing-grpc` audience; only `commerce-orders-workload` is
  accepted, with `CommerceLicenseRead` for `GetCurrentLicense` and
  `CommerceLicenseVerify` for `VerifyLicense`. The shared interceptor requires
  `teck-tenant-id` metadata after authorization, validates the directory and
  initializes `OperationContext`. Handlers additionally require the request
  tenant/order/subscription/desired-revision binding to equal the
  `teck-commerce-*` metadata and that scope. Orders calls use the generated
  `Teck.Cloud.Commerce.Orders.V2` client through `AddCommerceOperationCredentials`
  with audience `commerce-orders-grpc` and the scoped workload principal.
- Settings (injected managed secrets, never committed):
  `ConnectionStrings:LicensingWrite` (required), `ConnectionStrings:LicensingRead`
  (optional fallback), `ConnectionStrings:rabbitmq` or `RabbitMq:Uri`,
  `CommerceOrders:GrpcAddress`, `Commerce:Identity:*` for `CommerceAuth`,
  `Commerce:Identity:TenantReaderSecret` for the read-only organization directory,
  `ConnectionStrings:redis` (Sentinel by default; isolated fixtures set
  `CommerceLicensing:Redis:Standalone=true`),
  `CommerceLicensing:ActiveKeyId`, `CommerceLicensing:KeyRing:<i>:{KeyId,PublicKey,
  PrivateKey,PassPhrase}`, optional `CommerceLicensing:Grpc:ListenUrl`,
  `CommerceLicensing:Grpc:CleartextHttp2`. Credentials come only from the host's
  secret source. A malformed key ring stops ordinary startup.
- Before startup run the same Release host with `--migrate` and only
  `ConnectionStrings:LicensingWrite` against the pre-created primary. This applies
  the write-context migrations and lets Wolverine provision `licensing_messages`.
  Normal startup and restart never migrate or repair storage.
- Wolverine consumes `commerce.license-desired.v1` and publishes
  `commerce.license-state.v1`; durable inbox/outbox and generation fencing carry
  restart/replay behavior. Health/OTEL/Serilog come from the shared foundation.
- Use `tests/integration/Licensing.IntegrationTests` for the private service and
  `tests/integration/Commerce.IntegrationTests` for cross-service acceptance.

Follow [database migrations](../../../../../docs/development/database-migrations.md).
Scaffold from the write context. Never edit EF output or add migration SQL.
Wolverine provisions its storage during `--migrate`. Keep DDL out of normal startup.
