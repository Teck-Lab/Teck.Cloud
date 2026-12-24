using ErrorOr;
using FastEndpoints;
using Keycloak.AuthServices.Authorization;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.DecideOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Host.Http.DecideAdminCommerceOrder;

/// <summary>Approves or rejects one order in an administrative tenant.</summary>
/// <param name="bus">The application message bus.</param>
/// <param name="operation">The established operation identity.</param>
public sealed class DecideAdminCommerceOrderEndpoint(IMessageBus bus, OperationContext operation) : EndpointWithoutRequest
{
    /// <inheritdoc/>
    public override void Configure()
    {
        _ = Version(ServiceApi.V1);
        Post("/{version}/admin/commerce/tenants/{tenantId}/orders/{orderId:guid}/decision");
        Policies(CommerceAuth.OrdersDecidePolicy);
        Options(builder => builder
            .RequireProtectedResource("admin-orders", "decide")
            .WithName("decideAdminCommerceOrder")
            .WithMetadata(OperationScope.AdministrativeTenant("tenantId", CommerceAuth.OrdersDecidePolicy)));
    }

    /// <inheritdoc/>
    public override async Task HandleAsync(CancellationToken ct)
    {
        var tenantId = Route<string>("tenantId")!;
        var orderId = Route<Guid>("orderId");
        using var body = await CommerceMutationBody.ReadAsync(HttpContext.Request.Body, CommerceMutationBody.Shape.Decision, ct).ConfigureAwait(false);
        var root = body?.RootElement ?? default;
        var decision = CommerceMutationBody.ReadString(CommerceMutationBody.Member(root, "decision"));
        var reason = CommerceMutationBody.ReadString(CommerceMutationBody.Member(root, "reason"))?.Trim();
        var revision = CommerceMutationBody.ReadRevision(CommerceMutationBody.Member(root, "expectedRevision"));
        if (decision is not ("approve" or "reject") ||
            string.IsNullOrWhiteSpace(reason) || reason.Length > 512 || revision is not > 0)
        {
            _ = await Send.ResultAsync(CommerceHttpFailure.Result("invalid_request")).ConfigureAwait(false);
            return;
        }

        var result = await bus.InvokeForTenantAsync<ErrorOr<AdminOrderDto>>(
            tenantId,
            new DecideOrderCommand(
                tenantId,
                orderId,
                string.Equals(decision, "approve", StringComparison.Ordinal) ? Decision.Approve : Decision.Reject,
                reason,
                revision.Value,
                operation.ActorId!),
            ct).ConfigureAwait(false);
        _ = await Send.ResultAsync(
            result.IsError
                ? CommerceHttpFailure.Result(result.FirstError.Code)
                : Results.Json(CommerceAdminViews.ToAdminView(result.Value), CommerceHttpViews.WebJson))
            .ConfigureAwait(false);
    }
}
