using ErrorOr;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;
using Wolverine.Attributes;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrderWorkQueue.V1;

/// <summary>Dispatches the validated work-queue request through its bounded merge service.</summary>
[NonTransactional]
public static class ListAdminOrderWorkQueueQueryHandler
{
    /// <summary>Runs the queue over the already-resolved staff grant scope.</summary>
    /// <param name="query">The validated work-queue query.</param>
    /// <param name="orders">An unused read dependency retained by the query-handler contract.</param>
    /// <param name="directory">The assigned-UUID organization directory.</param>
    /// <param name="bus">The application message bus.</param>
    /// <param name="cursors">The scope-bound discovery cursor codec.</param>
    /// <param name="clock">The application clock.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A merged bounded queue page, or a stable error.</returns>
    public static Task<ErrorOr<QueuePageDto>> HandleAsync(
        ListAdminOrderWorkQueueQuery query,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        IStaffOrganizationDirectory directory,
        IMessageBus bus,
        IStaffDiscoveryCursorCodec cursors,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(bus);
        ArgumentNullException.ThrowIfNull(cursors);
        ArgumentNullException.ThrowIfNull(clock);
        _ = orders;
        return new ListAdminOrderWorkQueueService(directory, bus, cursors, clock)
            .ExecuteAsync(
                query.Scope,
                query.Status,
                query.MinAgeHours,
                query.MaxAgeHours,
                query.Limit!.Value,
                query.Cursor,
                cancellationToken);
    }
}
