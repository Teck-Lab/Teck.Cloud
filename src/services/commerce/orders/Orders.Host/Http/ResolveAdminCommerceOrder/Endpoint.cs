using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ResolveAdminCommerceOrder;

/// <summary>Resolves the owning active organization for one exact order identifier.</summary>
/// <param name="bus">The application message bus.</param>
public sealed class ResolveAdminCommerceOrderEndpoint(IMessageBus bus)
    : Endpoint<OrderLookupRequest, OrganizationResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<OrderLookupRequest>(BindingSource.RouteValues));
        _ = Version(ServiceApi.V1);
        Get("/{version}/admin/commerce/order-lookup/{orderId}");
        Policies(CommerceAuth.OrdersReadPolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(503)
            .RequireProtectedResource("admin-orders", "read")
            .WithName("resolveAdminCommerceOrder")
            .WithMetadata(OperationScope.Global)
            .WithMetadata(PublicOperationMetadata.Instance)
            .WithMetadata(new StaffGrantRequirement(CommerceAuth.OrdersReadPermission, RouteTenantParameter: null, Operation: "resolveAdminCommerceOrder")));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(OrderLookupRequest req, CancellationToken ct)
    {
        var scope = StaffGrantRequestContext.Require(HttpContext);
        var result = await bus.InvokeAsync<ErrorOr<OrganizationDto>>(
            new ResolveAdminCommerceOrderQuery(scope, req.OrderId),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(StaffWorkspaceResponseProjection.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
