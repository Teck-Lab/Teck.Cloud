using System.Globalization;
using ErrorOr;
using FluentValidation;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using SharedKernel.Core.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.CheckCurrentEntitlement.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;
using OrdersRpc = Teck.Cloud.Commerce.Orders.V2;

namespace Teck.Cloud.Commerce.Orders.Host.Grpc;

/// <summary>Checks authoritative entitlement facts for the authorized Licensing workload.</summary>
/// <param name="bus">The local message bus.</param>
/// <param name="operation">The interceptor-established operation identity.</param>
public sealed class OrdersGrpcService(IMessageBus bus, OperationContext operation) : OrdersRpc.Orders.OrdersBase
{
    /// <inheritdoc/>
    [Authorize(Policy = CommerceAuth.EntitlementCheckPolicy)]
    public override Task<OrdersRpc.CheckCurrentEntitlementResponse> CheckCurrentEntitlement(
        OrdersRpc.CheckCurrentEntitlementRequest request,
        ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return CheckCurrentEntitlementAsync(request, context);
    }

    private static OrdersRpc.CheckCurrentEntitlementResponse InvalidRequest() =>
        throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);

    private async Task<OrdersRpc.CheckCurrentEntitlementResponse> CheckCurrentEntitlementAsync(
        OrdersRpc.CheckCurrentEntitlementRequest request,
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

        try
        {
            var result = await bus.InvokeForTenantAsync<ErrorOr<EntitlementCheckDto>>(
                tenant,
                new CheckCurrentEntitlementQuery(tenant, orderId, subscriptionId, request.DesiredRevision),
                context.CancellationToken).ConfigureAwait(false);
            return result.IsError
                ? throw CommerceRpc.Error(result.FirstError.Code)
                : new OrdersRpc.CheckCurrentEntitlementResponse { Eligible = result.Value.Eligible };
        }
        catch (ValidationException)
        {
            return InvalidRequest();
        }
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
