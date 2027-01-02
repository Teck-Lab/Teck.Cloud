using ErrorOr;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Discovery;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.Responses;
using Wolverine;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminWorkspace.V1;

/// <summary>Resolves one authorized organization identity and dispatches its tenant-scoped workspace read.</summary>
/// <param name="directory">The Keycloak organization directory.</param>
/// <param name="bus">The application message bus.</param>
public sealed class GetAdminWorkspaceService(IStaffOrganizationDirectory directory, IMessageBus bus)
{
    /// <summary>Opens one authorized organization workspace.</summary>
    /// <param name="tenantId">The validated canonical organization UUID.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The workspace, or a stable error.</returns>
    public Task<ErrorOr<WorkspaceDto>> ExecuteAsync(string tenantId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return StaffDiscoveryRunner.RunAsync(token => ExecuteCoreAsync(tenantId, token), cancellationToken);
    }

    private async Task<ErrorOr<WorkspaceDto>> ExecuteCoreAsync(string tenantId, CancellationToken cancellationToken)
    {
        var organization = await directory.FindAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (organization.IsError)
        {
            return StaffDiscoveryRunner.DependencyUnavailable();
        }

        if (organization.Value is not { } active)
        {
            return Error.Forbidden(CommerceErrorCodes.Forbidden, "The organization is not available.");
        }

        try
        {
            var orders = await bus.InvokeForTenantAsync<ErrorOr<IReadOnlyList<OrderSummaryDto>>>(
                tenantId,
                new GetAdminWorkspaceQuery(tenantId),
                cancellationToken).ConfigureAwait(false);
            return orders.IsError
                ? orders.FirstError
                : new WorkspaceDto(new OrganizationDto(tenantId, active.DisplayName), orders.Value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return StaffDiscoveryRunner.DependencyUnavailable();
        }
    }
}
