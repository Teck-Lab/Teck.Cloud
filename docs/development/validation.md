# Validation boundaries

Validation belongs to the owner of the thing being validated. Transport adapters
keep binding and admission checks, Application owns deterministic message rules,
and Domain owns aggregate invariants. Do not duplicate a rule in more than one
layer; earlier feedback is allowed only when the owning layer still enforces the
rule.

## Ownership

| Boundary                   | Owner                                                                                             | Rules                                                                                                                                                      |
| -------------------------- | ------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------- |
| HTTP binding and admission | Host FastEndpoints request DTO and optional `Validator<TRequest>`                                 | JSON/route/query/header binding, required-versus-null shape, transport formats and limits that binding cannot express.                                     |
| Use-case input             | Application validator beside the command or query                                                 | Deterministic checks of values carried by the message, such as non-empty identifiers, allowed enum values, lengths, positive revisions and request limits. |
| External event input       | Application consumer validator under the consuming capability's `EventHandlers/IntegrationEvents` | The published event grammar and consumer-specific deterministic checks. Do not place this validator in the shared contract namespace.                      |
| Business invariants        | Domain aggregate or value object                                                                  | State-dependent and cross-field invariants, ownership of persisted facts and stable domain `ErrorOr` errors.                                               |
| Tenant authority           | Shared tenant middleware before handler discovery work                                            | Envelope/payload tenant binding, active-tenant lookup and tenant scope initialization. A validator must not duplicate `TenantId` authority rules.          |

Host validators are optional. Omit a Host validator when FastEndpoints binding
already enforces the transport shape. Keep any Host validator sealed and
stateless because FastEndpoints reuses validator instances. The generated
endpoint template intentionally has no Host validator; it generates the
Application validator beside the command or query instead.

HTTP and gRPC adapters translate an Application `ValidationException`; ordinary
not-found, conflict, forbidden, stale-revision and unsupported-option outcomes
remain typed `ErrorOr` results.

## HTTP requests

FastEndpoints discovers validators from the generated endpoint type lists passed
to `AddServiceApi` in business hosts and `AddFoundationApi` in the shared fixture.
Bind route, query, header and body inputs from their declared sources. Keep
transport-only checks in `Validator<TRequest>`:

- Preserve the difference between an absent member and an explicit zero or
  `false` where the wire contract distinguishes them.
- Keep required members nullable when `null` has distinct meaning, then reject
  null at the Host boundary rather than letting it collapse into another command
  such as clearing a basket.
- Keep a combined transport validator when the wire contract must report
  multiple binding-field errors together. Do not split it in a way that loses
  the complete error list or changes error precedence.
- Use `OverridePropertyName` for a wire field name that differs from the C#
  member name, for example `Idempotency-Key`. Keep all value rules for that field
  in the owning Application validator.

[SharedKernel `ValidationProblems`](../../src/shared/SharedKernel.Infrastructure/Http/ValidationProblems.cs)
builds the public Problem Details shape used by FastEndpoints binding errors,
`ErrorOr` validation errors and translated Application validator failures. Use
`invalid_request` for invalid input. Each `errors` entry supplies the public
field `name`, `reason` and `code`. Never expose attempted values, binder messages,
raw JSON paths, keys, exception text or dependency details.

Use `ValidationProblems.FromErrors` for public `ErrorOr` validation errors and
`ValidationProblems.FromValidationFailures` when translating a Wolverine
`ValidationException` at an adapter. Application property paths stay in the
message's vocabulary; the adapter maps them to public wire paths, including
nested paths such as `selection.offerId` and `selection.addOnCodes`. Keep public
field alias maps at that adapter, not in Application validators.

The endpoint keeps its own success response and generated
[OpenAPI contract](../architecture/service-structure.md#api-documentation).
Eligible endpoints carry `PublicOperationMetadata.Instance`; the generated
endpoint template includes that metadata, and its host opts in with a generated
`SampleServicePublicProblemContract` that maps Application validation failures
through `ValidationProblems`. Extend that contract for service-specific empty
auth responses or dependency failures when those codes are introduced. The
service owns domain status and code decisions, such as Orders mapping an
unsupported selection to `422 unsupported_option`. The
[v1 gateway contract](../../contracts/commerce/http/v1/edge-and-service-http.md)
preserves the service's complete public Problem Details response, including the
validation list. Test field names, reasons and codes through both gateways. A
gateway generates its own error only when admission or transport fails before
forwarding.

### Public problem translation

HTTP failure translation is an explicit, metadata-selected pipeline in
`SharedKernel.Infrastructure/Http`:

- [PublicProblemExtensions](../../src/shared/SharedKernel.Infrastructure/Http/PublicProblemExtensions.cs)
  registers the service contract and installs separate status-page and
  exception-handling branches only for endpoints carrying
  `PublicOperationMetadata.Instance`.
- [PublicProblemExceptionHandler](../../src/shared/SharedKernel.Infrastructure/Http/PublicProblemExceptionHandler.cs)
  invokes the service-owned `IPublicProblemContract` only after route selection
  and listener isolation and before authentication, authorization and scope.
- The service contract, such as
  [OrdersPublicProblemContract](../../src/services/commerce/orders/Orders.Host/Http/OrdersPublicProblemContract.cs),
  owns frozen response codes and JSON shape. Mark only eligible public business
  operations with the metadata; do not install global exception rewriting.
- Metadata alone selects the pipeline; it does not install it. An existing
  service must register `AddPublicProblemContract<TContract>()`, call
  `UsePublicOperationStatusPages()` and `UsePublicOperationExceptionHandling()`
  in its host pipeline before authentication and scope, and provide a contract
  that maps its Application validation failures and public field names. The
  generated endpoint and host templates include that wiring.

Preserve these failure boundaries:

- A mapped validation failure returns the service's sanitized validation
  Problem Details. An unknown Application validator failure is not silently
  downgraded.
- Known unavailable dependencies return the service's safe 503 when the adapter
  can classify the failure explicitly. Do not treat every `IOException`,
  timeout, `OperationCanceledException`, provider exception, aggregate or
  unknown exception as a dependency fault.
- Caller or host cancellation retains transport ownership. Never synthesize a
  dependency or defect body for it.
- Preserve started responses, Kestrel request-body limits such as `413` and
  malformed-request statuses. FastEndpoints binding remains distinct from
  exception translation.
- An unexpected exception in an eligible operation returns generic framework
  Problem Details `500` with a correlated `traceId` and one private server
  diagnostic. Do not include exception messages, payloads, credentials, tenant
  data or unbounded input in the response or log message, and do not invent a
  500-specific public code.
- Empty `401` and `403` responses receive the service's Problem Details body only
  when the response is truly empty. Preserve existing headers such as
  `WWW-Authenticate` and never overwrite an existing body. Missing routes retain
  their normal `404`.

`PublicProblemTests` in SharedKernel exercises the shared handler branches.
`CommerceSameRealmDenialTests` exercises the Orders contract through direct
Orders and Admin, and `ApiTests` exercises the shared FastEndpoints pipeline.

## gRPC

Keep private gRPC binding, workload authentication/authorization and tenant
admission at the Host adapter before Wolverine dispatch. Translate only the
Application `ValidationException` to `InvalidArgument` with a single
`teck-commerce-error-code: invalid_request` trailer; do not expose validator
messages. Preserve accepted canonical encodings, including zero, stale or
nonexistent bindings whose expected result is an eligible `false` response.
The real HTTP/2 fixture in `CommercePrivateRpcDenialTests` proves the trailer,
admission check, no handler work and a permitted control read.

## Wolverine messages

`UseFoundationMessaging<TWrite>` enables `WolverineFx.FluentValidation` once
through
[WolverineValidationExtensions](../../src/shared/SharedKernel.Infrastructure/Messaging/WolverineValidationExtensions.cs).
Wolverine discovers public `IValidator<TMessage>` implementations in the
configured Application assembly and runs the owning validator once before the
handler. An invalid message throws `FluentValidation.ValidationException`; the
handler is not invoked. Do not add a second assembly scanner, manually invoke the
same validator in an endpoint or handler, or create an empty validator for a
message with no deterministic rules.

Put a command or query validator in the owning versioned feature slice. Put an
external event validator in the consuming capability's
`EventHandlers/IntegrationEvents` area. The compiled architecture rules enforce
sealed validators, allowed locations and ownership; generated endpoint templates
follow the same layout.

For `ITenantMessage`, shared tenant middleware establishes and validates tenant
scope before Application validation and handler work. Do not duplicate tenant
existence or authority in a validator. The generated static handler order is
tenant middleware, then FluentValidation, then handler.

`WolverineValidationTests` proves discovery, rejected and accepted paths and
one validation invocation per message. Tenant-bound Orders bus cases in
`OrdersMutationValidationTests` prove the same ordering through the real host
bus.

The foundation path uses Wolverine's default validator assembly scan at startup.
That scan is not trim-safe and does not claim Native AOT support. Prefer public,
stateless validators without scoped constructor dependencies so generated static
handlers stay simple and inspectable.

## Broker consumers

Broker handlers must classify failures deliberately:

- Deterministic invalid input (`ValidationException`) and missing, inactive or
  inconsistent tenant scope (`TenantMessageScopeException`) are permanent
  failures and dead-letter immediately with no handler work or committed effect.
- A typed transient dependency failure, such as an unavailable tenant directory,
  may use a bounded native Wolverine retry policy. Bound both retry count and
  delay, and dead-letter when the bound is exhausted.
- Preserve the typed failure distinction; do not catch every
  `InvalidOperationException` as transient or permanent tenant failure.
- Apply policies only to the named consumer chain. Leave unrelated handlers,
  Licensing cooldowns and local dispatch unchanged.
- Select Wolverine storage explicitly for the dead-letter queue when the service
  uses durable Wolverine storage. Keep durable inbox deduplication and the
  existing route; verify failed attempts do not change domain rows or emit
  success events, and valid stale or replayed facts remain compatible.

The Orders `LicenseStateEvent` consumer follows this policy. Its validator checks
the published event grammar, including active/inactive state, matching positive
revisions and active-only fields. It accepts every contract-valid form,
including empty identifiers and the published 64-character `KeyId` width; the
inherited 32-character storage limit is a storage concern, not a reason to narrow
the validator. Its failure action records a fixed safe diagnostic instead of the
default validator message, which would embed the malformed event payload.
`CommerceMessagingCompatibilityTests` exercises real RabbitMQ, durable state,
bounded retries, dead-letter storage and a later valid sentinel.

## Enforcement and tests

- [Service structure](../architecture/service-structure.md#feature-and-transport-flow)
  and the compiled `Teck.Cloud.ArchitectureRules` enforce validator placement,
  validator type shape, transport ownership and direct endpoint repository
  dependency boundaries. They do not use source scanners for semantic rules.
- `TransportBoundaryTests` keeps request/response ownership, serializer metadata,
  endpoint and listener checks, and allows zero Host validators while enforcing
  the namespace for any transport-only validator that remains.
- Test validation at the smallest real boundary: invalid payloads reject before
  handler or protected data access, accepted controls reach the handler,
  complete public error lists survive gateways, and broker failures preserve
  committed facts. Do not add tests for wiring or duplicate source-text checks.
- The generated endpoint, command and query templates place rules in
  Application and omit a mandatory Host validator. Generated hosts opt into the
  shared public problem pipeline, endpoints carry the public-operation metadata,
  and the generated `ServiceArchitectureTests` exposes the optional
  `ExternalEventConsumerNamespace` declaration. `bun run verify:templates`
  generates GET, POST, PUT, PATCH and DELETE shapes, builds them, exercises
  invalid and valid generated static dispatch and the five verb mappings, and
  runs the generated test suites.

See [Agent instructions](agent-instructions.md), [service templates](service-templates.md)
and [messaging](../architecture/messaging.md) for the surrounding ownership and
verification rules.
