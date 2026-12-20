using System.Globalization;
using ErrorOr;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckCurrentEntitlement.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;
using OrdersV2 = Teck.Cloud.Commerce.Orders.V2;

namespace Teck.Cloud.Commerce.Orders.Host.Grpc;

/// <summary>The only private v2 Orders RPC; it answers from authoritative primary facts for the scoped Licensing workload.</summary>
/// <param name="bus">The local message bus.</param>
/// <param name="operation">The interceptor-established operation identity.</param>
public sealed class OrdersV2GrpcService(IMessageBus bus, OperationContext operation) : OrdersV2.Orders.OrdersBase
{
    /// <inheritdoc/>
    [Authorize(Policy = CommerceAuth.EntitlementCheckPolicy)]
    public override Task<OrdersV2.CheckCurrentEntitlementResponse> CheckCurrentEntitlement(
        OrdersV2.CheckCurrentEntitlementRequest request,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return CheckCurrentEntitlementAsync(request, context);
    }

    private async Task<OrdersV2.CheckCurrentEntitlementResponse> CheckCurrentEntitlementAsync(
        OrdersV2.CheckCurrentEntitlementRequest request,
        ServerCallContext context)
    {
        var tenant = RequireTenant();
        if (!string.Equals(request.TenantId, tenant, StringComparison.Ordinal)
            || !Guid.TryParseExact(request.OrderId, "D", out var orderId)
            || !Guid.TryParseExact(request.SubscriptionId, "D", out var subscriptionId)
            || !string.Equals(
                CommerceAuth.RequireBindingMetadata(context, CommerceAuth.TenantBindingMetadataKey),
                tenant,
                StringComparison.Ordinal)
            || !string.Equals(
                CommerceAuth.RequireBindingMetadata(context, CommerceAuth.OrderBindingMetadataKey),
                request.OrderId,
                StringComparison.Ordinal)
            || !string.Equals(
                CommerceAuth.RequireBindingMetadata(context, CommerceAuth.SubscriptionBindingMetadataKey),
                request.SubscriptionId,
                StringComparison.Ordinal)
            || !string.Equals(
                CommerceAuth.RequireBindingMetadata(context, CommerceAuth.DesiredRevisionBindingMetadataKey),
                request.DesiredRevision.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal))
        {
            throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);
        }

        var result = await bus.InvokeForTenantAsync<ErrorOr<EntitlementCheckDto>>(
            tenant,
            new CheckCurrentEntitlementQuery(tenant, orderId, subscriptionId, request.DesiredRevision),
            context.CancellationToken).ConfigureAwait(false);
        return result.IsError
            ? throw CommerceRpc.Error(result.FirstError.Code)
            : new OrdersV2.CheckCurrentEntitlementResponse { Eligible = result.Value.Eligible };
    }

    private string RequireTenant()
    {
        string? tenantId;
        try
        {
            tenantId = operation.Scope.TenantId;
        }
        catch (InvalidOperationException)
        {
            tenantId = null;
        }

        return tenantId ?? throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);
    }
}
