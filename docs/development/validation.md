# Validation boundaries

Teck.Cloud uses FluentValidation at two runtime boundaries. Keep each validator with
its owning request or message type and test the boundary that invokes it.

## HTTP requests

Host endpoints use the standard `FastEndpoints.Validator<TRequest>` base class.
FastEndpoints discovers validators from the generated endpoint type lists passed to
`AddServiceApi` in business hosts and `AddFoundationApi` in the shared fixture.
The corresponding middleware runs them before endpoint handlers and returns
RFC-compatible Problem Details with status 400 for invalid input. Keep these validators
stateless because FastEndpoints reuses validator instances.

Bind route, query, header and body inputs from their declared sources. Validate
required IDs, formats and ranges in `Validator<TRequest>`. Keep state-dependent
decisions in application handlers and enforce durable uniqueness in storage.
For each typed request, put one concrete validator in the request's namespace.
Share a request and validator in `Http/Common/` only when the input rules match.
The [Commerce transport tests](../../tests/architecture/Commerce.ArchitectureTests/TransportBoundaryTests.cs)
check this on compiled endpoint types.

[SharedKernel ValidationProblems](../../src/shared/SharedKernel.Infrastructure/Http/ValidationProblems.cs)
builds the same public Problem Details shape for FastEndpoints validation
and ErrorOr validation results. Register this once in `UseServiceApi` so
starting several hosts in a test process cannot change the response format.
Use `invalid_request` for invalid input. Each entry in `errors` supplies
a public field `name`, `reason` and `code`.

Use the validator's property path. Nested fields use camelCase. Set
`OverridePropertyName` on a rule for a header such as `Idempotency-Key` or
a wrapped body with a different wire name. Binding failures without a
validator path use `request`. Never expose attempted values, binder messages,
raw JSON paths, keys or dependency details. Keep field lists out of services.

Application errors have no binding path. Pass all public validation errors
to `ValidationProblems.FromErrors` and use only caller-safe descriptions.
The service owns domain status and code decisions, such as Orders returning
422 for `unsupported_option`. The endpoint keeps its own success response
and generated [OpenAPI](../architecture/service-structure.md#api-documentation).

The [v1 gateway contract](../../contracts/commerce/http/v1/edge-and-service-http.md)
preserves the service's complete public Problem Details response, including
the validation list. Test field names, reasons and codes through both gateways.
The gateway generates its own errors for failed admission or transport.

The `ApiTests` WebApplicationFactory test posts both invalid and valid requests through
the actual HTTP pipeline. It asserts the error status and Problem Details body, then
checks that valid input reaches the endpoint and is returned successfully. This is a
fixture proof of FastEndpoints integration, not a deployed business service.

## Wolverine messages

`UseFoundationMessaging<TWrite>` enables the `WolverineFx.FluentValidation` middleware
through `UseFoundationValidation`. Wolverine discovers public `IValidator<TMessage>`
implementations from the configured application assembly and runs them before command,
local-message or consumer handlers. An invalid message throws
`FluentValidation.ValidationException`; the handler is not invoked. The focused
`WolverineValidationTests` test starts Wolverine without a database or broker and
asserts both the rejected and accepted invocation paths.

The foundation path uses Wolverine's default validator assembly scan at startup. That
scan is not trim-safe, and the shared helper does not currently expose an explicit
registration mode. Do not use this path in a trimmed or Native AOT deployment without
adding a deliberate explicit-registration path and testing that host. Teck.Cloud does
not claim full Native AOT support. Prefer public, stateless validators without scoped
constructor dependencies because generated handler code works best with that shape.

HTTP and Wolverine validation produce different error contracts: FastEndpoints returns
Problem Details to the caller, while Wolverine stops an invalid handler invocation
with a validation exception. Validate messages before mutating aggregates; a validator
is not a replacement for domain invariants or database constraints.
