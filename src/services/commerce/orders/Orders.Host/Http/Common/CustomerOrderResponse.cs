using System.Text.Json.Serialization;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Customer-visible order with its confirmed license.</summary>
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
/// <param name="License">Present only after confirmation by Licensing.</param>
public sealed record CustomerOrderResponse(
    Guid OrderId,
    Guid SubscriptionId,
    string OfferId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProductFamilyId,
    string Tier,
    IReadOnlyList<string> AddOnCodes,
    MoneyDto Total,
    string Status,
    uint Revision,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    LicenseResponse? License);
