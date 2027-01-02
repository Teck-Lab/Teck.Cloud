using ErrorOr;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Orders.Application.Orders.Identity;
using Teck.Cloud.Commerce.Orders.Application.Orders.Mapping;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine.Attributes;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrderWorkQueue.V1;

/// <summary>Reads one tenant-scoped page of effective work-queue order summaries.</summary>
[NonTransactional]
public static class ListAdminOrderWorkQueueTenantHandler
{
    private const uint MaximumLimit = 100;

    /// <summary>Applies status, age and cursor predicates in SQL before bounded projection.</summary>
    /// <param name="query">The tenant-scoped work-queue query.</param>
    /// <param name="orders">The read-only order repository.</param>
    /// <param name="familyHistory">The historical family resolver.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The bounded tenant rows, or a stable error.</returns>
    public static Task<ErrorOr<IReadOnlyList<OrderSummaryDto>>> HandleAsync(
        ListAdminOrderWorkQueueTenantQuery query,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        OrderProductFamilyHistory familyHistory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(familyHistory);
        return query.Limit is 0 or > MaximumLimit
            ? Task.FromResult<ErrorOr<IReadOnlyList<OrderSummaryDto>>>(Error.Validation("invalid_request", "The limit must be between 1 and 100."))
            : HandleCoreAsync(query, orders, familyHistory, cancellationToken);
    }

    private static async Task<ErrorOr<IReadOnlyList<OrderSummaryDto>>> HandleCoreAsync(
        ListAdminOrderWorkQueueTenantQuery query,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        OrderProductFamilyHistory familyHistory,
        CancellationToken cancellationToken)
    {
        var rows = await orders.ListAsync(
            new AdminWorkQueueSpecification(
                query.ReferenceTime,
                query.Status,
                query.MinAgeHours,
                query.MaxAgeHours,
                query.After,
                query.Limit),
            cancellationToken).ConfigureAwait(false);
        return rows
            .Select(row => StaffWorkspaceProjection.Summary(OrderProjection.From(row, familyHistory), query.ReferenceTime))
            .ToArray();
    }
}
