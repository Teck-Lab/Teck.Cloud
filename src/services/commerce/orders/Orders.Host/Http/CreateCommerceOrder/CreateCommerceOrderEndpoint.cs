using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CreateOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.CreateCommerceOrder;

/// <summary>Creates or replays a checkout for the authenticated subject's basket revision.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
/// <param name="licenses">The confirmed customer license resolver.</param>
public sealed class CreateCommerceOrderEndpoint(
    IMessageBus bus,
    OperationContext operation,
    CommerceLicenseResolver licenses) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Post("/{version}/commerce/orders");
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder
            .RequireProtectedResource("orders", "create")
            .WithName("createCommerceOrder").WithMetadata(OperationScope.Tenant));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        using var body = await CommerceMutationBody.ReadAsync(HttpContext.Request.Body, CommerceMutationBody.Shape.Checkout, ct).ConfigureAwait(false);
        var basketRevision = CommerceMutationBody.ReadRevision(CommerceMutationBody.Member(body?.RootElement ?? default, "basketRevision"));
        var key = HttpContext.Request.Headers["Idempotency-Key"].ToString();
        if (basketRevision is null || !Guid.TryParseExact(key, "D", out _))
        {
            _ = await Send.ResultAsync(CommerceHttpFailure.Result("invalid_request")).ConfigureAwait(false);
            return;
        }

        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<CheckoutResultDto>>(
            tenant,
            new CreateOrderCommand(tenant, operation.ActorId!, basketRevision.Value, key),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(CommerceHttpFailure.Result(result.FirstError.Code)).ConfigureAwait(false);
            return;
        }

        var resolved = await licenses.ResolveAsync(result.Value.Order, ct).ConfigureAwait(false);
        if (resolved.IsError)
        {
            _ = await Send.ResultAsync(CommerceHttpFailure.Result(resolved.FirstError.Code)).ConfigureAwait(false);
            return;
        }

        _ = await Send.ResultAsync(
            Results.Json(
                new
                {
                    order = CommerceHttpViews.ToCustomerOrderView(resolved.Value.Order, resolved.Value.License),
                    checkoutUrl = result.Value.CheckoutUrl,
                },
                CommerceHttpViews.WebJson,
                statusCode: StatusCodes.Status201Created))
            .ConfigureAwait(false);
    }
}
