using System.Text.Json.Serialization;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Staff-visible order with approval, fulfillment and audit evidence.</summary>
/// <param name="OrderId">Order identifier.</param>
/// <param name="SubscriptionId">Subscription identifier.</param>
/// <param name="OfferId">Saved opaque catalog offer identifier.</param>
/// <param name="ProductFamilyId">Saved or historically proven product family, omitted when unknown.</param>
/// <param name="Tier">Selected database tier.</param>
/// <param name="AddOnCodes">Selected add-ons.</param>
/// <param name="Total">Total price in minor currency units.</param>
/// <param name="Status">Current lifecycle state.</param>
/// <param name="Revision">Optimistic concurrency token.</param>
/// <param name="CreatedAt">Creation time.</param>
/// <param name="UpdatedAt">Last change time.</param>
/// <param name="Payment">Payment state.</param>
/// <param name="Approval">Latest approval decision.</param>
/// <param name="Fulfillment">Placement state.</param>
/// <param name="Audit">Staff changes in recorded order.</param>
public sealed record AdminOrderResponse(
    Guid OrderId,
    Guid SubscriptionId,
    string OfferId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProductFamilyId,
    string Tier,
    IReadOnlyList<string> AddOnCodes,
    MoneyDto Total,
    string Status,
    uint Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    PaymentResponse Payment,
    ApprovalResponse Approval,
    FulfillmentResponse Fulfillment,
    IReadOnlyList<AuditResponse> Audit);
