using System.Globalization;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Teck.Cloud.Commerce.Orders.Domain.Common;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Mapping;

/// <summary>Projects the shared effective lifecycle facts into bounded staff summary contracts.</summary>
internal static class StaffWorkspaceProjection
{
    internal const string AwaitingApproval = "awaiting_approval";
    internal const string PaidNotReady = "paid_not_ready";
    internal const string ActivationFailed = "activation_failed";

    internal static OrderSummaryDto Summary(OrderView view, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new OrderSummaryDto(
            view.Id,
            view.SubscriptionId,
            Status(view.Status(now)),
            UtcTimestamp(view.CreatedAt),
            Fulfillment(view.ProjectedFulfillment(now)));
    }

    internal static string? QueueStatus(OrderSummaryDto summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return summary.Status switch
        {
            "pendingApproval" => AwaitingApproval,
            "pendingReadiness" => PaidNotReady,
            "failed" => ActivationFailed,
            _ => null,
        };
    }

    internal static string UtcTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    private static string Status(OrderStatus status) => status switch
    {
        OrderStatus.PendingPayment => "pendingPayment",
        OrderStatus.PendingApproval => "pendingApproval",
        OrderStatus.PendingReadiness => "pendingReadiness",
        OrderStatus.Active => "active",
        OrderStatus.Rejected => "rejected",
        OrderStatus.Failed => "failed",
        _ => throw new InvalidOperationException("Unknown order status."),
    };

    private static string Fulfillment(FulfillmentStatus status) => status switch
    {
        FulfillmentStatus.AwaitingEvidence => "awaitingEvidence",
        FulfillmentStatus.Verifying => "verifying",
        FulfillmentStatus.Ready => "ready",
        FulfillmentStatus.Failed => "failed",
        _ => throw new InvalidOperationException("Unknown fulfillment status."),
    };
}
