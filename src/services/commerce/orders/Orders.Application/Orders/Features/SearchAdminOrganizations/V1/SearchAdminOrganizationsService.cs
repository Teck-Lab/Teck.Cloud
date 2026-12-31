using ErrorOr;
using Teck.Cloud.Commerce.Orders.Application.Orders.Discovery;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.SearchAdminOrganizations.V1;

/// <summary>Searches only the active customer organizations explicitly assigned to the staff principal.</summary>
/// <param name="directory">The assigned-UUID organization directory.</param>
/// <param name="cursors">The scope-bound discovery cursor codec.</param>
public sealed class SearchAdminOrganizationsService(IStaffOrganizationDirectory directory, IStaffDiscoveryCursorCodec cursors)
{
    /// <summary>Matches display names within the assigned active organization set and pages by stable name order.</summary>
    /// <param name="scope">The resolved staff grant scope.</param>
    /// <param name="name">The required display-name substring.</param>
    /// <param name="limit">The page size from 1 through 100.</param>
    /// <param name="cursor">The optional opaque continuation cursor.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A bounded page of matching organizations, or a stable error.</returns>
    public Task<ErrorOr<OrganizationPageDto>> ExecuteAsync(
        StaffGrantScope scope,
        string name,
        uint limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(name);
        return ExecuteCoreAsync(scope, name, limit, cursor, cancellationToken);
    }

    private static int Compare(string leftName, string leftTenant, string rightName, string rightTenant)
    {
        var nameOrder = StringComparer.OrdinalIgnoreCase.Compare(leftName, rightName);
        return nameOrder != 0 ? nameOrder : StringComparer.Ordinal.Compare(leftTenant, rightTenant);
    }

    private async Task<ErrorOr<OrganizationPageDto>> ExecuteCoreAsync(
        StaffGrantScope scope,
        string name,
        uint limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var trimmed = name.Trim();
        var normalizedQuery = trimmed.ToLowerInvariant();
        StaffSearchCursorPosition? after = null;
        if (cursor is not null)
        {
            var decoded = cursors.DecodeSearch(scope, normalizedQuery, limit, cursor);
            if (decoded.IsError)
            {
                return decoded.FirstError;
            }

            after = decoded.Value;
        }

        var organizations = await StaffDiscoveryRunner.ResolveActiveOrganizationsAsync(
            directory,
            scope.TenantIds,
            cancellationToken).ConfigureAwait(false);
        if (organizations.IsError)
        {
            return organizations.FirstError;
        }

        var sorted = organizations.Value
            .Where(organization => organization.DisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                && (after is null || Compare(organization.DisplayName, organization.TenantId, after.DisplayName, after.TenantId) > 0))
            .OrderBy(static organization => organization.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static organization => organization.TenantId, StringComparer.Ordinal)
            .ToArray();
        var hasMore = sorted.Length > limit;
        var page = sorted.Take((int)limit).Select(static organization => new OrganizationDto(
            organization.TenantId,
            organization.DisplayName)).ToArray();
        var next = hasMore && page.Length > 0
            ? cursors.EncodeSearch(
                scope,
                normalizedQuery,
                limit,
                new StaffSearchCursorPosition(page[^1].DisplayName, page[^1].TenantId))
            : null;
        return new OrganizationPageDto(page, next);
    }
}
