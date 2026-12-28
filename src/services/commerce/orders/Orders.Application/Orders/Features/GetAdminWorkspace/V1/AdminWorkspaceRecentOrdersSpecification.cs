using Ardalis.Specification;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminWorkspace.V1;

/// <summary>Tenant-scoped, immutable creation-ordered recent order summaries.</summary>
public sealed class AdminWorkspaceRecentOrdersSpecification : Specification<OrderReadModel>
{
    /// <summary>Initializes a new instance of the <see cref="AdminWorkspaceRecentOrdersSpecification"/> class.</summary>
    public AdminWorkspaceRecentOrdersSpecification()
    {
        _ = Query.OrderByDescending(order => order.CreatedAt)
            .ThenBy(order => order.SortKey)
            .Take(10);
    }
}
