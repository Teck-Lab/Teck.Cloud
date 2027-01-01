using ErrorOr;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>Reads the customer organization directory for authorized staff.</summary>
public interface IStaffOrganizationDirectory
{
    /// <summary>Reads all active organizations in pages from Keycloak.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>Active customer organizations or a dependency error if any page fails.</returns>
    Task<ErrorOr<IReadOnlyList<StaffOrganization>>> ListActiveAsync(CancellationToken cancellationToken);

    /// <summary>Resolves one organization UUID from the authoritative directory.</summary>
    /// <param name="tenantId">The canonical organization UUID.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The active organization, null for an authoritative absence or disabled organization, or a dependency error.</returns>
    Task<ErrorOr<StaffOrganization?>> FindAsync(string tenantId, CancellationToken cancellationToken);
}
