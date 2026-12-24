namespace Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceOrder;

/// <summary>One staff action.</summary>
/// <param name="OrderId">Order identifier.</param>
/// <param name="ActorId">Staff identifier.</param>
/// <param name="Action">Action performed.</param>
/// <param name="Reason">Reason for change.</param>
/// <param name="OccurredAt">Action time.</param>
public sealed record AuditResponse(
    Guid OrderId,
    string ActorId,
    string Action,
    string? Reason,
    DateTimeOffset OccurredAt);
