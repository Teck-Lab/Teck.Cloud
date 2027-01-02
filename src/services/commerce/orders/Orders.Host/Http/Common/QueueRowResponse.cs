namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>One read-only work-queue row linking to the existing order detail.</summary>
/// <param name="Organization">The owning authorized organization.</param>
/// <param name="Order">The bounded order summary.</param>
/// <param name="QueueStatus">The effective queue classification.</param>
public sealed record QueueRowResponse(OrganizationResponse Organization, OrderSummaryResponse Order, string QueueStatus);
