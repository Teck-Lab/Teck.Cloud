using System.Text.Json;
using ErrorOr;
using Microsoft.Kiota.Abstractions;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Security;

/// <summary>Resolves only explicitly assigned organization UUIDs through the existing cached Keycloak tenant store.</summary>
/// <param name="store">The real Keycloak-backed tenant store using the least-privileged tenant-reader identity.</param>
public sealed class KeycloakStaffOrganizationDirectory(KeycloakTenantStore store) : IStaffOrganizationDirectory
{
    private const int MaximumDisplayNameLength = 255;

    private static readonly Error Unavailable =
        Error.Failure(CommerceErrorCodes.DependencyUnavailable, "The organization directory is unavailable.");

    /// <inheritdoc/>
    public async Task<ErrorOr<StaffOrganization?>> FindAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(tenantId, "D", out var parsed) || !string.Equals(parsed.ToString("D"), tenantId, StringComparison.Ordinal))
        {
            return Unavailable;
        }

        try
        {
            var organization = await store.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
            return organization is null
                ? (StaffOrganization?)null
                : Validate(tenantId, organization);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ApiException or HttpRequestException or JsonException or IOException or TimeoutException or InvalidOperationException)
        {
            return Unavailable;
        }
    }

    private static ErrorOr<StaffOrganization?> Validate(string tenantId, KeycloakTenantInfo organization) =>
        !string.Equals(organization.Id, tenantId, StringComparison.Ordinal)
        || string.IsNullOrWhiteSpace(organization.Name)
        || organization.Name.Length > MaximumDisplayNameLength
            ? Unavailable
            : new StaffOrganization(tenantId, organization.Name.Trim());
}
