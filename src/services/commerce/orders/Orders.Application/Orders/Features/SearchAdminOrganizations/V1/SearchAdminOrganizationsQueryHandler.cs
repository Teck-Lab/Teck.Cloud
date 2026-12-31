using ErrorOr;
using SharedKernel.Core.Database;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine.Attributes;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.SearchAdminOrganizations.V1;

/// <summary>Dispatches the validated organization-name search through its application service.</summary>
[NonTransactional]
public static class SearchAdminOrganizationsQueryHandler
{
    /// <summary>Runs the search over the already-resolved staff grant scope.</summary>
    /// <param name="query">The validated search query.</param>
    /// <param name="orders">An unused read dependency retained by the query-handler contract.</param>
    /// <param name="directory">The assigned-UUID organization directory.</param>
    /// <param name="cursors">The scope-bound discovery cursor codec.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A bounded page of matching active organizations, or a stable error.</returns>
    public static Task<ErrorOr<OrganizationPageDto>> HandleAsync(
        SearchAdminOrganizationsQuery query,
        IGenericReadRepository<OrderReadModel, Guid> orders,
        IStaffOrganizationDirectory directory,
        IStaffDiscoveryCursorCodec cursors,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(cursors);
        _ = orders;
        return new SearchAdminOrganizationsService(directory, cursors)
            .ExecuteAsync(query.Scope, query.Name!, query.Limit!.Value, query.Cursor, cancellationToken);
    }
}
