using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceOrder;

/// <summary>Returns one order in an administrative tenant for staff review.</summary>
/// <param name="bus">The application message bus.</param>
public sealed class GetAdminCommerceOrderEndpoint(IMessageBus bus) : EndpointWithoutRequest<AdminOrderResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        SerializerContext(OrdersJsonContext.Default);
        _ = Version(ServiceApi.V1);
        Get("/{version}/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}");
        Policies(CommerceAuth.OrdersReadPolicy);
        Options(builder => builder
            .RequireProtectedResource("admin-orders", "read")
            .WithName("getAdminCommerceOrder")
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersReadPolicy)));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var tenantId = Route<string>("tenantId")!;
        var orderId = Route<Guid>("orderId");
        var result = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenantId,
            new GetAdminOrderQuery(tenantId, orderId),
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.FirstError)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(AdminOrderMapper.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
