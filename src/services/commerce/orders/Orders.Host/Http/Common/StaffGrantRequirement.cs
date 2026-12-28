namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Server-owned metadata declaring the primary staff grant required by an Orders endpoint.</summary>
/// <param name="Permission">The exact required operation permission name.</param>
/// <param name="RouteTenantParameter">The route parameter holding the tenant UUID, or null for a bounded discovery route.</param>
/// <param name="Operation">The stable discovery operation name for the scoped authorization audit, or null for tenant routes.</param>
public sealed record StaffGrantRequirement(string Permission, string? RouteTenantParameter, string? Operation);
