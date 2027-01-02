using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Projects bounded staff workspace contracts into generated HTTP response models.</summary>
internal static class StaffWorkspaceResponseProjection
{
    internal static OrganizationResponse ToResponse(OrganizationDto organization)
    {
        ArgumentNullException.ThrowIfNull(organization);
        return new OrganizationResponse(organization.TenantId, organization.DisplayName);
    }

    internal static OrganizationPageResponse ToResponse(OrganizationPageDto page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return new OrganizationPageResponse([.. page.Items.Select(ToResponse)], page.NextCursor);
    }

    internal static OrderSummaryResponse ToResponse(OrderSummaryDto summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return new OrderSummaryResponse(
            summary.OrderId,
            summary.SubscriptionId,
            summary.Status,
            summary.CreatedAt,
            summary.FulfillmentStatus);
    }

    internal static WorkspaceResponse ToResponse(WorkspaceDto workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return new WorkspaceResponse(
            Organization: ToResponse(workspace.Organization),
            RecentOrders: [.. workspace.RecentOrders.Select(ToResponse)]);
    }

    internal static QueuePageResponse ToResponse(QueuePageDto page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return new QueuePageResponse(
            Items:
            [
                .. page.Items.Select(static row => new QueueRowResponse(
                    Organization: ToResponse(row.Organization),
                    Order: ToResponse(row.Order),
                    QueueStatus: row.QueueStatus)),
            ],
            NextCursor: page.NextCursor);
    }
}
