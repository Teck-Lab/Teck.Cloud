using ErrorOr;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>Resolves assigned customer organization UUIDs without unbounded enumeration.</summary>
public interface IStaffOrganizationDirectory
{
    /// <summary>Resolves one assigned organization UUID from the authoritative directory.</summary>
    /// <param name="tenantId">The canonical organization UUID assigned to the staff principal.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The active organization, null for an authoritative absence or disabled organization, or a dependency error.</returns>
    Task<ErrorOr<StaffOrganization?>> FindAsync(string tenantId, CancellationToken cancellationToken);
}
