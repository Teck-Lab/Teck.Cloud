using System.Globalization;
using Grpc.Core;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Licensing.Application.Entitlements.Ports;
using OrdersRpc = Teck.Cloud.Commerce.Orders.V2;

namespace Teck.Cloud.Commerce.Licensing.Infrastructure.Clients.Orders;

/// <summary>Scoped internal Orders v2 call; every non-canonical result fails closed as unavailable.</summary>
/// <param name="client">The managed Orders gRPC client with workload credentials.</param>
/// <param name="clock">The application clock for bounded deadlines.</param>
public sealed class OrdersEntitlementClient(OrdersRpc.Orders.OrdersClient client, TimeProvider clock) : IOrdersEntitlementClient
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    /// <inheritdoc/>
    public async Task<EntitlementCheckStatus> CheckAsync(
        string tenantId,
        Guid orderId,
        Guid subscriptionId,
        uint desiredRevision,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(tenantId, "D", out _) || orderId == Guid.Empty || subscriptionId == Guid.Empty || desiredRevision == 0)
        {
            return EntitlementCheckStatus.Unavailable;
        }

        var headers = new Metadata
        {
            { CommerceAuth.TenantBindingMetadataKey, tenantId },
            { CommerceAuth.OrderBindingMetadataKey, orderId.ToString("D") },
            { CommerceAuth.SubscriptionBindingMetadataKey, subscriptionId.ToString("D") },
            { CommerceAuth.DesiredRevisionBindingMetadataKey, desiredRevision.ToString(CultureInfo.InvariantCulture) },
        };

        try
        {
            var call = client.CheckCurrentEntitlementAsync(
                new OrdersRpc.CheckCurrentEntitlementRequest
                {
                    TenantId = tenantId,
                    OrderId = orderId.ToString("D"),
                    SubscriptionId = subscriptionId.ToString("D"),
                    DesiredRevision = desiredRevision,
                },
                headers,
                clock.GetUtcNow().Add(Deadline).UtcDateTime,
                cancellationToken);
            var response = await call.ResponseAsync.ConfigureAwait(false);

            // A clean OK with no commerce error trailer is the only canonical success. A trace or
            // other unrelated trailer is ignored; a stable code on OK is contradictory metadata and
            // fails closed before the protobuf eligible value can become a positive Licensing result.
            var contradictory = CommerceRpc.ReadErrorCode(call.GetStatus().StatusCode, call.GetTrailers()) is not null;
            return (contradictory, response.Eligible) switch
            {
                (true, _) => EntitlementCheckStatus.Unavailable,
                (false, true) => EntitlementCheckStatus.Eligible,
                (false, false) => EntitlementCheckStatus.NotEligible,
            };
        }
        catch (RpcException)
        {
            return EntitlementCheckStatus.Unavailable;
        }
        catch (HttpRequestException)
        {
            return EntitlementCheckStatus.Unavailable;
        }
        catch (InvalidOperationException)
        {
            return EntitlementCheckStatus.Unavailable;
        }
    }
}
