namespace Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

/// <summary>A bounded page of active authorized customer organizations.</summary>
/// <param name="Items">Matching organizations in stable name order.</param>
/// <param name="NextCursor">The opaque continuation cursor, or null at the end.</param>
public sealed record OrganizationPageDto(IReadOnlyList<OrganizationDto> Items, string? NextCursor);
