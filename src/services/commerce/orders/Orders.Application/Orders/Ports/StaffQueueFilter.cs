namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>Normalized work-queue filters bound into a continuation cursor.</summary>
/// <param name="Status">The canonical queue status filter, or null for all eligible statuses.</param>
/// <param name="MinAgeHours">The inclusive minimum elapsed whole hours, or null when unbounded.</param>
/// <param name="MaxAgeHours">The inclusive maximum elapsed whole hours, or null when unbounded.</param>
public sealed record StaffQueueFilter(string? Status, int? MinAgeHours, int? MaxAgeHours);
