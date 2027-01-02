namespace Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

/// <summary>One authorized organization workspace with at most ten recent orders.</summary>
/// <param name="Organization">The canonical organization identity.</param>
/// <param name="RecentOrders">Recent orders newest first.</param>
public sealed record WorkspaceDto(OrganizationDto Organization, IReadOnlyList<OrderSummaryDto> RecentOrders);
