using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;

namespace Teck.Cloud.Commerce.Orders.Host.Http.ResolveAdminCommerceOrder;

/// <summary>Resolves the owning active organization for one exact order identifier.</summary>
/// <param name="resolve">The bounded discovery service.</param>
public sealed class ResolveAdminCommerceOrderEndpoint(ResolveAdminOrderService resolve)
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
            .WithMetadata(new StaffGrantRequirement(CommerceAuth.OrdersReadPermission, RouteTenantParameter: null, Operation: "resolveAdminCommerceOrder")));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(OrderLookupRequest req, CancellationToken ct)
    {
        if (!Guid.TryParseExact(req.OrderId, "D", out var orderId))
        {
            _ = await Send.ResultAsync(OrderProblems.From([
                Error.Validation("invalid_request", "The order id must be a canonical lowercase UUID."),
            ])).ConfigureAwait(false);
            return;
        }

        var scope = StaffGrantRequestContext.Require(HttpContext);
        var result = await resolve.ExecuteAsync(scope, orderId, ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(StaffWorkspaceResponseProjection.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
