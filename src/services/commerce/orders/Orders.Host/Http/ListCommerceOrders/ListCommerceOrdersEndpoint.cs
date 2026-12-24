using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListCustomerOrders.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ListCommerceOrders;

/// <summary>Lists the authenticated subject's orders with a scoped opaque cursor.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
/// <param name="licenses">The confirmed customer license resolver.</param>
public sealed class ListCommerceOrdersEndpoint(
    IMessageBus bus,
    OperationContext operation,
    CommerceLicenseResolver licenses) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Get("/{version}/commerce/orders");
        Policies(CommerceAuth.CustomerPolicy);
        Options(builder => builder
            .RequireProtectedResource("orders", "read")
            .WithName("listCommerceOrders").WithMetadata(OperationScope.Tenant));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var limit = uint.TryParse(HttpContext.Request.Query["limit"], out var parsed) ? parsed : 0;
        var tenant = operation.Scope.TenantId!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<PagedResultDto<CustomerOrderDto>>>(
            tenant,
            new ListCustomerOrdersQuery(tenant, operation.ActorId!, limit, HttpContext.Request.Query["cursor"]),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(CommerceHttpFailure.Result(result.FirstError.Code)).ConfigureAwait(false);
            return;
        }

        var resolved = new List<CommerceLicenseResolver.ResolvedOrder>(result.Value.Items.Count);
        foreach (var order in result.Value.Items)
        {
            var item = await licenses.ResolveAsync(order, ct).ConfigureAwait(false);
            if (item.IsError)
            {
                _ = await Send.ResultAsync(CommerceHttpFailure.Result(item.FirstError.Code)).ConfigureAwait(false);
                return;
            }

            resolved.Add(item.Value);
        }

        resolved.Sort(static (left, right) => CommerceHttpViews.CompareCustomerOrders(left.Order, right.Order));
        _ = await Send.ResultAsync(
            Results.Json(
                new
                {
                    items = resolved.Select(static item => CommerceHttpViews.ToCustomerOrderView(item.Order, item.License)),
                    nextCursor = result.Value.NextCursor,
                },
                CommerceHttpViews.WebJson))
            .ConfigureAwait(false);
    }
}
