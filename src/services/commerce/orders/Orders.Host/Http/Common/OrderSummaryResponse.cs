namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>One bounded recent-order summary without audit, license or provider detail.</summary>
/// <param name="OrderId">Order identifier.</param>
/// <param name="SubscriptionId">Subscription identifier when available.</param>
/// <param name="Status">Effective admin order status.</param>
/// <param name="CreatedAt">UTC order creation timestamp ending in Z.</param>
/// <param name="FulfillmentStatus">Effective fulfillment status when available.</param>
public sealed record OrderSummaryResponse(
    Guid OrderId,
    Guid? SubscriptionId,
    string Status,
    string CreatedAt,
    string? FulfillmentStatus);
