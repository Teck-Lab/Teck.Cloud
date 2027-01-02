using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Entitlements;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetCustomerOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceOrder;

/// <summary>Returns one order belonging to the authenticated subject.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
/// <param name="licenses">The confirmed customer license resolver.</param>
public sealed class GetCommerceOrderEndpoint(
    IMessageBus bus,
    OperationContext operation,
    CommerceLicenseResolver licenses) : Endpoint<OrderByIdRequest, CustomerOrderResponse>
{
    internal const string RouteName = "getCommerceOrder";

    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<OrderByIdRequest>(BindingSource.RouteValues));
        _ = Version(ServiceApi.V1);
        Get("/orders/{orderId:guid}");
        Group<CustomerCommerceGroup>();
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503)
            .RequireProtectedResource("orders", "read")
            .WithName(RouteName)
            .WithMetadata(OperationScope.Tenant)
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(OrderByIdRequest req, CancellationToken ct)
    {
        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<CustomerOrderDto>>(
            tenant,
            new GetCustomerOrderQuery(tenant, operation.ActorId!, req.OrderId),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        var resolved = await licenses.ResolveAsync(result.Value, ct).ConfigureAwait(false);
        if (resolved.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(resolved.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(CustomerOrderMapper.ToResponse(resolved.Value), ct).ConfigureAwait(false);
    }
}
