using System.Collections.Frozen;
using System.Security.Claims;
using System.Text.Json;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Keycloak.AuthServices.Common.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Core.MultiTenancy;

namespace Teck.Cloud.Commerce.Contracts;

/// <summary>Establishes one validated tenant scope for commerce gRPC handlers after endpoint authorization.</summary>
public sealed class CommerceScopeInterceptor : Interceptor
{
    private static readonly FrozenSet<string> StaffPolicies =
        new HashSet<string>(StringComparer.Ordinal)
        {
            CommerceAuth.OrdersReadPolicy,
            CommerceAuth.OrdersDecidePolicy,
            CommerceAuth.PlacementRecordPolicy,
            CommerceAuth.EntitlementCheckPolicy,
            CommerceAuth.LicenseReadPolicy,
        }.ToFrozenSet(StringComparer.Ordinal);

    private readonly FrozenSet<string> _internalClients;

    /// <summary>Initializes a new instance of the <see cref="CommerceScopeInterceptor"/> class.</summary>
    /// <param name="options">The host identity settings.</param>
    public CommerceScopeInterceptor(CommerceAuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _internalClients = CommerceAuth.RequireInternalClients(options).ToFrozenSet(StringComparer.Ordinal);
    }

    /// <inheritdoc/>
    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(continuation);
        return InvokeAsync();

        async Task<TResponse> InvokeAsync()
        {
            await EstablishAsync(context).ConfigureAwait(false);
            return await continuation(request, context).ConfigureAwait(false);
        }
    }

    private static string SelectCustomerTenant(HttpContext http)
    {
        try
        {
            return CommerceAuth.SelectedOrganizationId(http);
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static string? OrganizationTenant(ClaimsPrincipal principal)
    {
        try
        {
            var organizations = principal.GetOrganizations();
            return organizations.Count switch
            {
                0 => null,
                1 when Guid.TryParseExact(organizations[0].Id, "D", out var tenant) => tenant.ToString("D"),
                _ => string.Empty,
            };
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private static string? TenantFrom(Metadata headers)
    {
        var values = headers.Where(entry => string.Equals(entry.Key, CommerceAuth.TenantMetadataKey, StringComparison.Ordinal)).ToArray();
        return values.Length == 1 && Guid.TryParseExact(values[0].Value, "D", out var tenant)
            ? tenant.ToString("D")
            : null;
    }

    private static string ResolveCustomerTenant(HttpContext http, string[] policies, string? metadataTenant)
    {
        if (policies.Any(policy => !string.Equals(policy, CommerceAuth.CustomerPolicy, StringComparison.Ordinal)))
        {
            throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);
        }

        var tenant = SelectCustomerTenant(http);
        return tenant.Length == 0
            ? throw CommerceRpc.Error(CommerceErrorCodes.Forbidden)
            : RequireMatchingMetadataTenant(tenant, metadataTenant);
    }

    private static string RequireMatchingMetadataTenant(string tenant, string? metadataTenant) =>
        metadataTenant is null || string.Equals(metadataTenant, tenant, StringComparison.Ordinal)
            ? tenant
            : throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);

    private async Task EstablishAsync(ServerCallContext context)
    {
        var http = context.GetHttpContext();
        if (http.User.Identity?.IsAuthenticated != true)
        {
            throw CommerceRpc.Error(CommerceErrorCodes.Unauthenticated);
        }

        var policies = http.GetEndpoint()?.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .Select(metadata => metadata.Policy)
            .Where(policy => !string.IsNullOrWhiteSpace(policy))
            .Select(policy => policy!)
            .ToArray() ?? [];
        var metadataTenant = TenantFrom(context.RequestHeaders);
        var tenant = policies.Contains(CommerceAuth.CustomerPolicy, StringComparer.Ordinal)
            ? ResolveCustomerTenant(http, policies, metadataTenant)
            : ResolveStaffTenant(http, policies, metadataTenant);

        var services = http.RequestServices;
        var directory = services.GetService<ITenantDirectory>()
            ?? throw new InvalidOperationException("Commerce gRPC handlers require a registered ITenantDirectory.");
        if (!await directory.IsActiveAsync(tenant, context.CancellationToken).ConfigureAwait(false))
        {
            throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);
        }

        services.GetRequiredService<OperationContext>().Initialize(DataScope.ForTenant(tenant), http.User.FindFirstValue("sub"));
        _ = System.Diagnostics.Activity.Current?.SetTag("tenant.id", tenant);
    }

    private string ResolveStaffTenant(HttpContext http, string[] policies, string? metadataTenant)
    {
        if (policies.Length == 0 || !policies.All(StaffPolicies.Contains))
        {
            throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);
        }

        var tenant = metadataTenant ?? throw CommerceRpc.Error(CommerceErrorCodes.InvalidRequest);
        var clientId = CommerceAuth.CallerClientId(http.User) ?? throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);
        if (!_internalClients.Contains(clientId))
        {
            // Roles and audience alone never authorize tenancy; every staff/internal
            // caller must also be a designated workload client.
            throw CommerceRpc.Error(CommerceErrorCodes.Forbidden);
        }

        var delegatedTenant = OrganizationTenant(http.User);
        return delegatedTenant is not null && !string.Equals(delegatedTenant, tenant, StringComparison.Ordinal)
            ? throw CommerceRpc.Error(CommerceErrorCodes.Forbidden)
            : tenant;
    }
}
