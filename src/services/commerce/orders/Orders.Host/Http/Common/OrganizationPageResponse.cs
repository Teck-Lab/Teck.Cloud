namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>A bounded page of active authorized customer organizations.</summary>
/// <param name="Items">Matching organizations in stable name order.</param>
/// <param name="NextCursor">The opaque continuation cursor, or null at the end.</param>
public sealed record OrganizationPageResponse(IReadOnlyList<OrganizationResponse> Items, string? NextCursor);
