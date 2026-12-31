using ErrorOr;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;
using Wolverine.Attributes;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;

/// <summary>Dispatches the validated exact-order lookup through its bounded discovery service.</summary>
[NonTransactional]
public static class ResolveAdminCommerceOrderQueryHandler
{
    /// <summary>Resolves the owning organization after canonical order-id validation.</summary>
    /// <param name="query">The validated lookup query.</param>
    /// <param name="orders">An unused read dependency retained by the query-handler contract.</param>
    /// <param name="directory">The assigned-UUID organization directory.</param>
    /// <param name="bus">The application message bus.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The owning organization, or the sanitized not-found error.</returns>
    public static Task<ErrorOr<OrganizationDto>> HandleAsync(
        ResolveAdminCommerceOrderQuery query,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        IStaffOrganizationDirectory directory,
        IMessageBus bus,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(bus);
        _ = orders;
        return new ResolveAdminOrderService(directory, bus)
            .ExecuteAsync(query.Scope, Guid.ParseExact(query.OrderId, "D"), cancellationToken);
    }
}
