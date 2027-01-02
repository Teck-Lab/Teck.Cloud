using ErrorOr;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Discovery;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.SearchAdminOrganizations.V1;

/// <summary>Searches only the active customer organizations.</summary>
/// <param name="directory">The Keycloak organization directory.</param>
/// <param name="cursors">The scope-bound discovery cursor codec.</param>
public sealed class SearchAdminOrganizationsService(IStaffOrganizationDirectory directory, IStaffDiscoveryCursorCodec cursors)
{
    /// <summary>Matches display names within the active organization set and pages by stable name order.</summary>
    /// <param name="scope">The authenticated cursor identity.</param>
    /// <param name="name">The required display-name substring.</param>
    /// <param name="limit">The page size from 1 through 100.</param>
    /// <param name="cursor">The optional opaque continuation cursor.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>A bounded page of matching organizations, or a stable error.</returns>
    public Task<ErrorOr<OrganizationPageDto>> ExecuteAsync(
        StaffCursorIdentity scope,
        string name,
        uint limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(name);
        return StaffDiscoveryRunner.RunAsync(
            token => ExecuteCoreAsync(scope, name, limit, cursor, token),
            cancellationToken);
    }

    private static int Compare(string leftName, string leftTenant, string rightName, string rightTenant)
    {
        var nameOrder = StringComparer.OrdinalIgnoreCase.Compare(leftName, rightName);
        return nameOrder != 0 ? nameOrder : StringComparer.Ordinal.Compare(leftTenant, rightTenant);
    }

    private async Task<ErrorOr<OrganizationPageDto>> ExecuteCoreAsync(
        StaffCursorIdentity scope,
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

        var organizations = await directory.ListActiveAsync(cancellationToken).ConfigureAwait(false);
        if (organizations.IsError)
        {
            return organizations.FirstError;
        }

        StaffOrganization? anchor = null;
        if (after is not null)
        {
            anchor = organizations.Value.FirstOrDefault(
                organization => string.Equals(organization.TenantId, after.TenantId, StringComparison.Ordinal));
            if (anchor is null
                || !string.Equals(
                    after.DisplayNameHash,
                    StaffSearchCursorPosition.HashDisplayName(anchor.DisplayName),
                    StringComparison.Ordinal))
            {
                return Error.Validation(CommerceErrorCodes.InvalidRequest, "The cursor is invalid for this operation.");
            }
        }

        var sorted = organizations.Value
            .Where(organization => organization.DisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                && (anchor is null || Compare(organization.DisplayName, organization.TenantId, anchor.DisplayName, anchor.TenantId) > 0))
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
                new StaffSearchCursorPosition(
                    page[^1].TenantId,
                    StaffSearchCursorPosition.HashDisplayName(page[^1].DisplayName)))
            : null;
        return new OrganizationPageDto(page, next);
    }
}
