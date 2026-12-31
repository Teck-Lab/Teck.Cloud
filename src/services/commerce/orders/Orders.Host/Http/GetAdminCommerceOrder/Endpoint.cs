using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceOrder;

/// <summary>Returns one order in an administrative tenant for staff review.</summary>
/// <param name="bus">The application message bus.</param>
public sealed class GetAdminCommerceOrderEndpoint(IMessageBus bus) : Endpoint<OrderByIdRequest, AdminOrderResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<OrderByIdRequest>(BindingSource.RouteValues));
        _ = Version(ServiceApi.V1);
        Get("/{version}/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}");
        Policies(CommerceAuth.OrdersReadPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503)
            .RequireProtectedResource("admin-orders", "read")
            .WithName("getAdminCommerceOrder")
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersReadPolicy))
            .WithMetadata(new StaffGrantRequirement(CommerceAuth.OrdersReadPermission, "tenantId", Operation: null))
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(OrderByIdRequest req, CancellationToken ct)
    {
        var tenantId = Route<string>("tenantId")!;
        var result = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenantId,
            new GetAdminOrderQuery(tenantId, req.OrderId),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(AdminOrderMapper.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
