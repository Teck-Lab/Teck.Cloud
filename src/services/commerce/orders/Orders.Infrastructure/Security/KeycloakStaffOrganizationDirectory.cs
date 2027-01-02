using ErrorOr;
using Keycloak.AuthServices.Sdk.Kiota;
using Keycloak.AuthServices.Sdk.Kiota.Admin;
using Microsoft.Extensions.Options;
using Microsoft.Kiota.Abstractions;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using StackExchange.Redis;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using ZiggyCreatures.Caching.Fusion;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Security;

/// <summary>Reads active customer organizations with the existing Keycloak tenant-reader account.</summary>
/// <param name="tenantDirectory">The decorated active-tenant directory path.</param>
/// <param name="store">The real Keycloak-backed tenant store using the least-privileged tenant-reader identity.</param>
/// <param name="client">The authorized customer realm client.</param>
/// <param name="options">The configured customer realm.</param>
public sealed class KeycloakStaffOrganizationDirectory(
    ITenantDirectory tenantDirectory,
    KeycloakTenantStore store,
    KeycloakAdminApiClient client,
    IOptions<KeycloakAdminClientOptions> options) : IStaffOrganizationDirectory
{
    private const int MaximumDisplayNameLength = 255;

    private static readonly Error Unavailable =
        Error.Failure(CommerceErrorCodes.DependencyUnavailable, "The organization directory is unavailable.");

    /// <inheritdoc/>
    public async Task<ErrorOr<IReadOnlyList<StaffOrganization>>> ListActiveAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 50;
        var organizations = new Dictionary<string, StaffOrganization>(StringComparer.Ordinal);
        var offset = 0;
        try
        {
            var directory = client.Admin.Realms[options.Value.Realm].Organizations;
            while (true)
            {
                var page = await directory.GetAsync(
                    request =>
                    {
                        request.QueryParameters.First = offset;
                        request.QueryParameters.Max = pageSize;
                    },
                    cancellationToken).ConfigureAwait(false);
                if (page is null)
                {
                    return Unavailable;
                }

                foreach (var item in page)
                {
                    if (item.Enabled is false)
                    {
                        continue;
                    }

                    if (item.Enabled is null || !Guid.TryParseExact(item.Id, "D", out var id)
                        || string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > MaximumDisplayNameLength)
                    {
                        return Unavailable;
                    }

                    var tenantId = id.ToString("D");
                    if (!organizations.TryAdd(tenantId, new StaffOrganization(tenantId, item.Name.Trim())))
                    {
                        return Unavailable;
                    }
                }

                if (page.Count < pageSize)
                {
                    return organizations.Values.OrderBy(static organization => organization.TenantId, StringComparer.Ordinal).ToArray();
                }

                offset += page.Count;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable;
        }
        catch (Exception exception) when (exception is ApiException or HttpRequestException)
        {
            return Unavailable;
        }
    }

    /// <inheritdoc/>
    public async Task<ErrorOr<StaffOrganization?>> FindAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(tenantId, "D", out var parsed) || !string.Equals(parsed.ToString("D"), tenantId, StringComparison.Ordinal))
        {
            return Unavailable;
        }

        try
        {
            if (!await tenantDirectory.IsActiveAsync(tenantId, cancellationToken).ConfigureAwait(false))
            {
                return (StaffOrganization?)null;
            }

            var organization = await store.GetAsync(tenantId, cancellationToken).ConfigureAwait(false);
            return organization is null
                ? (StaffOrganization?)null
                : Validate(tenantId, organization);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TenantDirectoryUnavailableException)
        {
            return Unavailable;
        }
        catch (ApiException exception) when (exception.ResponseStatusCode is (>= 500 and <= 599) or 408)
        {
            return Unavailable;
        }
        catch (Exception exception) when (exception is RedisException
            or FusionCacheBackplaneException
            or FusionCacheDistributedCacheException
            or FusionCacheDistributedLockerException
            or FusionCacheSerializationException)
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
