namespace Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceOrder;

/// <summary>Staff placement evidence.</summary>
/// <param name="Status">Verification state.</param>
/// <param name="PlacementId">Placement identifier.</param>
/// <param name="EvidenceReference">Evidence reference.</param>
/// <param name="ObservedAt">Observation time.</param>
/// <param name="FailureCode">Stable failure code.</param>
public sealed record FulfillmentResponse(
    string Status,
    string? PlacementId,
    string? EvidenceReference,
    DateTimeOffset? ObservedAt,
    string? FailureCode);
