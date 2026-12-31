using ErrorOr;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Discovery;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;

/// <summary>Resolves the owning active organization of one exact order inside the effective grant scope.</summary>
/// <param name="directory">The assigned-UUID organization directory.</param>
/// <param name="bus">The application message bus.</param>
public sealed class ResolveAdminOrderService(IStaffOrganizationDirectory directory, IMessageBus bus)
{
    /// <summary>Searches only the authorized active tenant scopes for the exact order primary key.</summary>
    /// <param name="scope">The resolved staff grant scope.</param>
    /// <param name="orderId">The exact order identifier.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The owning organization, or the identical sanitized not-found error.</returns>
    public Task<ErrorOr<OrganizationDto>> ExecuteAsync(
        StaffGrantScope scope,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ExecuteCoreAsync(scope, orderId, cancellationToken);
    }

    private static Error NotFound() =>
        Error.NotFound(CommerceErrorCodes.NotFound, "The order is not available.");

    private async Task<ErrorOr<OrganizationDto>> ExecuteCoreAsync(
        StaffGrantScope scope,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        var organizations = await StaffDiscoveryRunner.ResolveActiveOrganizationsAsync(
            directory,
            scope.TenantIds,
            cancellationToken).ConfigureAwait(false);
        if (organizations.IsError)
        {
            return organizations.FirstError;
        }

        if (organizations.Value.Count == 0)
        {
            return NotFound();
        }

        var matches = await StaffDiscoveryRunner.RunBoundedAsync(
            organizations.Value,
            (organization, token) => bus.InvokeForTenantAsync<ErrorOr<bool>>(
                organization.TenantId,
                new ResolveAdminOrderQuery(organization.TenantId, orderId),
                token),
            cancellationToken).ConfigureAwait(false);
        if (matches.IsError)
        {
            return matches.FirstError;
        }

        var owners = organizations.Value
            .Where((_, index) => matches.Value[index])
            .ToArray();
        return owners.Length switch
        {
            0 => NotFound(),
            1 => new OrganizationDto(owners[0].TenantId, owners[0].DisplayName),
            _ => StaffDiscoveryRunner.DependencyUnavailable(),
        };
    }
}
