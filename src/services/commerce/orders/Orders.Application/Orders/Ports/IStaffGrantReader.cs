using ErrorOr;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>Reads the current primary staff grant assignments for one trusted admin principal.</summary>
public interface IStaffGrantReader
{
    /// <summary>Reads the distinct authorized customer organization UUIDs for one staff permission.</summary>
    /// <param name="issuer">The exact trusted admin issuer.</param>
    /// <param name="subject">The immutable staff subject.</param>
    /// <param name="permission">The required operation permission name.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The assigned organization UUIDs, or a fail-closed dependency error.</returns>
    Task<ErrorOr<IReadOnlyList<string>>> GetTenantIdsAsync(
        string issuer,
        string subject,
        string permission,
        CancellationToken cancellationToken);
}
