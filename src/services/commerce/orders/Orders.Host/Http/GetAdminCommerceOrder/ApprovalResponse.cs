namespace Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceOrder;

/// <summary>Staff approval decision.</summary>
/// <param name="Status">Approval state.</param>
/// <param name="ActorId">Deciding staff member.</param>
/// <param name="Reason">Decision reason.</param>
/// <param name="OccurredAt">Decision time.</param>
public sealed record ApprovalResponse(
    string Status,
    string? ActorId,
    string? Reason,
    DateTimeOffset? OccurredAt);
