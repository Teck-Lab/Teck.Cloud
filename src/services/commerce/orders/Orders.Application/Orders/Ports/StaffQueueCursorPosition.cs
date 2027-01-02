namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>The last returned order position and first-page clock for a work-queue continuation.</summary>
/// <param name="CreatedAt">The creation instant of the last returned order.</param>
/// <param name="SortKey">The canonical order sort key of the last returned order.</param>
/// <param name="OrderId">The identifier of the last returned order.</param>
public sealed record StaffQueueCursorPosition(DateTimeOffset CreatedAt, string SortKey, Guid OrderId);
