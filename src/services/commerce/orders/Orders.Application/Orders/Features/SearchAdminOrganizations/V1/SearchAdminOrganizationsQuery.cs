using ErrorOr;
using SharedKernel.Core.CQRS;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.SearchAdminOrganizations.V1;

/// <summary>Retrieves one bounded page of active authorized organizations matching a name.</summary>
/// <param name="Scope">The authenticated cursor identity.</param>
/// <param name="Name">The display-name substring supplied by the caller.</param>
/// <param name="Limit">The requested page size, or null when the caller supplied an invalid value.</param>
/// <param name="Cursor">The optional opaque continuation cursor.</param>
public sealed record SearchAdminOrganizationsQuery(
    StaffCursorIdentity Scope,
    string? Name,
    uint? Limit,
    string? Cursor)
    : IQuery<ErrorOr<OrganizationPageDto>>;
