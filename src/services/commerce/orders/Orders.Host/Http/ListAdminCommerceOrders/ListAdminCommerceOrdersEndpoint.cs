using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrders.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ListAdminCommerceOrders;

/// <summary>Lists one tenant's orders for staff review.</summary>
/// <param name="bus">The application message bus.</param>
public sealed class ListAdminCommerceOrdersEndpoint(IMessageBus bus) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Get("/{version}/admin/commerce/tenants/{tenantId}/orders");
        Policies(CommerceAuth.OrdersReadPolicy);
        Options(builder => builder
            .RequireProtectedResource("admin-orders", "read")
            .WithName("listAdminCommerceOrders")
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersReadPolicy)));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var tenantId = Route<string>("tenantId")!;
        var limit = uint.TryParse(HttpContext.Request.Query["limit"], out var parsed) ? parsed : 0;
        var result = await bus.InvokeForTenantAsync<ErrorOr<PagedResultDto<AdminOrderDto>>>(
            tenantId,
            new ListAdminOrdersQuery(tenantId, limit, HttpContext.Request.Query["cursor"]),
            ct).ConfigureAwait(false);
        _ = await Send.ResultAsync(
            result.IsError
                ? CommerceHttpFailure.Result(result.FirstError.Code)
                : Results.Json(
                    new { items = result.Value.Items.Select(CommerceAdminViews.ToAdminView), nextCursor = result.Value.NextCursor },
                    CommerceHttpViews.WebJson))
            .ConfigureAwait(false);
    }
}
