using ErrorOr;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Wolverine.Attributes;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;

/// <summary>Resolves one order primary key only inside the established authorized tenant scope.</summary>
[NonTransactional]
public static class ResolveAdminOrderHandler
{
    /// <summary>Checks the exact order identifier within the tenant-scoped read context.</summary>
    /// <param name="query">The tenant-scoped lookup query.</param>
    /// <param name="orders">The read-only order repository.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>True only when the order exists in this tenant scope.</returns>
    public static Task<ErrorOr<bool>> HandleAsync(
        ResolveAdminOrderQuery query,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(orders);
        return HandleCoreAsync(query.OrderId, orders, cancellationToken);
    }

    private static async Task<ErrorOr<bool>> HandleCoreAsync(
        Guid orderId,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        CancellationToken cancellationToken)
    {
        var order = await orders.FindByIdAsync(orderId, cancellationToken).ConfigureAwait(false);
        return order is not null;
    }
}
