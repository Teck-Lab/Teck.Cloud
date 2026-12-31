using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrders.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ListAdminCommerceOrders;

/// <summary>Lists one tenant's orders for staff review.</summary>
/// <param name="bus">The application message bus.</param>
public sealed class ListAdminCommerceOrdersEndpoint(IMessageBus bus) : Endpoint<OrderPageRequest, PagedResultDto<AdminOrderResponse>>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<OrderPageRequest>(BindingSource.QueryParams));
        _ = Version(ServiceApi.V1);
        Get("/{version}/admin/commerce/tenants/{tenantId}/orders");
        Policies(CommerceAuth.OrdersReadPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503)
            .RequireProtectedResource("admin-orders", "read")
            .WithName("listAdminCommerceOrders")
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersReadPolicy))
            .WithMetadata(new StaffGrantRequirement(CommerceAuth.OrdersReadPermission, "tenantId", Operation: null))
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(OrderPageRequest req, CancellationToken ct)
    {
        var tenantId = Route<string>("tenantId")!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<PagedResultDto<AdminOrderDto>>>(
            tenantId,
            new ListAdminOrdersQuery(tenantId, req.Limit!.Value, req.Cursor),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(new PagedResultDto<AdminOrderResponse>([.. result.Value.Items.Select(AdminOrderMapper.ToResponse)], result.Value.NextCursor), ct).ConfigureAwait(false);
    }
}
