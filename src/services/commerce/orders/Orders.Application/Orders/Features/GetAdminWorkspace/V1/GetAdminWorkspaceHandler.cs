using ErrorOr;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Orders.Application.Orders.Identity;
using Teck.Cloud.Commerce.Orders.Application.Orders.Mapping;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine.Attributes;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminWorkspace.V1;

/// <summary>Reads the bounded recent order summaries for one authorized tenant scope.</summary>
[NonTransactional]
public static class GetAdminWorkspaceHandler
{
    /// <summary>Reads at most ten recent orders using the effective lifecycle projection.</summary>
    /// <param name="query">The tenant-scoped workspace query.</param>
    /// <param name="orders">The read-only order repository.</param>
    /// <param name="clock">The application clock.</param>
    /// <param name="familyHistory">The historical family resolver.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The recent order summaries, or a stable error.</returns>
    public static Task<ErrorOr<IReadOnlyList<OrderSummaryDto>>> HandleAsync(
        GetAdminWorkspaceQuery query,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        TimeProvider clock,
        OrderProductFamilyHistory familyHistory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(familyHistory);
        return HandleCoreAsync(orders, clock, familyHistory, cancellationToken);
    }

    private static async Task<ErrorOr<IReadOnlyList<OrderSummaryDto>>> HandleCoreAsync(
        IGenericReadRepository<OrderReadModel, Guid> orders,
        TimeProvider clock,
        OrderProductFamilyHistory familyHistory,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var rows = await orders.ListAsync(new AdminWorkspaceRecentOrdersSpecification(), cancellationToken).ConfigureAwait(false);
        return rows
            .Select(row => StaffWorkspaceProjection.Summary(OrderProjection.From(row, familyHistory), now))
            .ToArray();
    }
}
