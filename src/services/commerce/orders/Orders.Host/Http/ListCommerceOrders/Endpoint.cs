using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Entitlements;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListCustomerOrders.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ListCommerceOrders;

/// <summary>Lists the authenticated subject's orders with a scoped opaque cursor.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
/// <param name="licenses">The confirmed customer license resolver.</param>
public sealed class ListCommerceOrdersEndpoint(
    IMessageBus bus,
    OperationContext operation,
    CommerceLicenseResolver licenses) : Endpoint<OrderPageRequest, PagedResultDto<CustomerOrderResponse>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<OrderPageRequest>(BindingSource.QueryParams));
        _ = Version(ServiceApi.V1);
        Get("/orders");
        Group<CustomerCommerceGroup>();
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503)
            .RequireProtectedResource("orders", "read")
            .WithName("listCommerceOrders")
            .WithMetadata(OperationScope.Tenant)
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(OrderPageRequest req, CancellationToken ct)
    {
        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<PagedResultDto<CustomerOrderDto>>>(
            tenant,
            new ListCustomerOrdersQuery(tenant, operation.ActorId!, req.Limit!.Value, req.Cursor),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        var resolved = new List<CommerceLicenseResolver.ResolvedOrder>(result.Value.Items.Count);
        foreach (var order in result.Value.Items)
        {
            var item = await licenses.ResolveAsync(order, ct).ConfigureAwait(false);
            if (item.IsError)
            {
                _ = await Send.ResultAsync(OrderProblems.From(item.Errors)).ConfigureAwait(false);
                return;
            }

            resolved.Add(item.Value);
        }

        var orders = resolved.OrderByDescending(item => item.Order.UpdatedAt)
            .ThenBy(item => item.Order.OrderId)
            .Select(CustomerOrderMapper.ToResponse).ToArray();
        _ = await Send.OkAsync(new PagedResultDto<CustomerOrderResponse>(orders, result.Value.NextCursor), ct).ConfigureAwait(false);
    }
}
