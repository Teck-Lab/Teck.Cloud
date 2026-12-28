namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>A bounded page of authorized work-queue rows.</summary>
/// <param name="Items">Matching rows in stable creation order.</param>
/// <param name="NextCursor">The opaque continuation cursor, or null at the end.</param>
public sealed record QueuePageResponse(IReadOnlyList<QueueRowResponse> Items, string? NextCursor);
