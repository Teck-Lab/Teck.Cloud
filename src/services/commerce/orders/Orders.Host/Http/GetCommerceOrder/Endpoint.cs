using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Entitlements;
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
    CommerceLicenseResolver licenses) : Endpoint<GetCommerceOrderRequest, CustomerOrderResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<GetCommerceOrderRequest>(BindingSource.RouteValues));
        SerializerContext(OrdersJsonContext.Default);
        _ = Version(ServiceApi.V1);
        Get("/{version}/commerce/orders/{orderId:guid}");
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder
            .RequireProtectedResource("orders", "read")
            .WithName("getCommerceOrder").WithMetadata(OperationScope.Tenant));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(GetCommerceOrderRequest req, CancellationToken ct)
    {
        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<CustomerOrderDto>>(
            tenant,
            new GetCustomerOrderQuery(tenant, operation.ActorId!, req.OrderId),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.FirstError)).ConfigureAwait(false);
            return;
        }

        var resolved = await licenses.ResolveAsync(result.Value, ct).ConfigureAwait(false);
        if (resolved.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(resolved.FirstError)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(CustomerOrderMapper.ToResponse(resolved.Value), ct).ConfigureAwait(false);
    }
}
