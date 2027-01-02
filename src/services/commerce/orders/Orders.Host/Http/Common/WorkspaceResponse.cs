namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>One authorized organization workspace with at most ten recent orders.</summary>
/// <param name="Organization">The canonical organization identity.</param>
/// <param name="RecentOrders">Recent orders newest first.</param>
public sealed record WorkspaceResponse(OrganizationResponse Organization, IReadOnlyList<OrderSummaryResponse> RecentOrders);
