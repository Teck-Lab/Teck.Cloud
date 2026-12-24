using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetCustomerOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceOrder;

/// <summary>Returns one order belonging to the authenticated subject.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
/// <param name="licenses">The confirmed customer license resolver.</param>
public sealed class GetCommerceOrderEndpoint(
    IMessageBus bus,
    OperationContext operation,
    CommerceLicenseResolver licenses) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Get("/{version}/commerce/orders/{orderId:guid}");
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder
            .RequireProtectedResource("orders", "read")
            .WithName("getCommerceOrder").WithMetadata(OperationScope.Tenant));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var orderId = Route<Guid>("orderId");
        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<CustomerOrderDto>>(
            tenant,
            new GetCustomerOrderQuery(tenant, operation.ActorId!, orderId),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(CommerceHttpFailure.Result(result.FirstError.Code)).ConfigureAwait(false);
            return;
        }

        var resolved = await licenses.ResolveAsync(result.Value, ct).ConfigureAwait(false);
        _ = await Send.ResultAsync(
            resolved.IsError
                ? CommerceHttpFailure.Result(resolved.FirstError.Code)
                : Results.Json(CommerceHttpViews.ToCustomerOrderView(resolved.Value.Order, resolved.Value.License), CommerceHttpViews.WebJson))
            .ConfigureAwait(false);
    }
}
