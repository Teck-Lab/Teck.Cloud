namespace Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

/// <summary>A bounded page of authorized work-queue rows.</summary>
/// <param name="Items">Matching rows in stable creation order.</param>
/// <param name="NextCursor">The opaque continuation cursor, or null at the end.</param>
public sealed record QueuePageDto(IReadOnlyList<QueueRowDto> Items, string? NextCursor);
