using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.Http;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.DecideOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Teck.Cloud.Commerce.Orders.Host.Http.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.DecideAdminCommerceOrder;

/// <summary>Approves or rejects one order in an administrative tenant.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
public sealed class DecideAdminCommerceOrderEndpoint(IMessageBus bus, OperationContext operation) : Endpoint<DecideAdminCommerceOrderRequest, AdminOrderResponse>
{
    /// <inheritdoc/>
    public override void Configure()
    {
        RequestBinder(new RequestBinder<DecideAdminCommerceOrderRequest>(BindingSource.JsonBody));
        _ = Version(ServiceApi.V1);
        Post("/{version}/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/decision");
        Policies(CommerceAuth.OrdersDecidePolicy);
        Options(builder => builder
            .ProducesProblem(400)
            .ProducesProblem(401)
            .ProducesProblem(403)
            .ProducesProblem(404)
            .ProducesProblem(409)
            .ProducesProblem(503)
            .RequireProtectedResource("admin-orders", "decide")
            .WithName("decideAdminCommerceOrder")
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersDecidePolicy))
            .WithMetadata(new StaffGrantRequirement(CommerceAuth.OrdersDecidePermission, "tenantId", Operation: null))
            .WithMetadata(PublicOperationMetadata.Instance));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(DecideAdminCommerceOrderRequest req, CancellationToken ct)
    {
        var tenantId = Route<string>("tenantId")!;
        var orderId = Route<Guid>("orderId");
        var decision = req.Decision switch
        {
            "approve" => Decision.Approve,
            "reject" => Decision.Reject,
            _ => default,
        };
        var command = new DecideOrderCommand(
            tenantId,
            orderId,
            decision,
            req.Reason?.Trim() ?? string.Empty,
            req.ExpectedRevision,
            operation.ActorId!);
        var result = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenantId,
            command,
            ct).ConfigureAwait(false);
        if (result.IsError)
        {
            _ = await Send.ResultAsync(OrderProblems.From(result.Errors)).ConfigureAwait(false);
            return;
        }

        _ = await Send.OkAsync(AdminOrderMapper.ToResponse(result.Value), ct).ConfigureAwait(false);
    }
}
