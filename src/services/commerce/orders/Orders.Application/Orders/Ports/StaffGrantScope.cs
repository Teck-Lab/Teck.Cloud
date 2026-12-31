namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>The effective staff grant scope resolved for one authenticated discovery request.</summary>
/// <param name="Issuer">The exact trusted admin issuer.</param>
/// <param name="Subject">The immutable staff subject.</param>
/// <param name="Permission">The required operation permission name.</param>
/// <param name="TenantIds">The distinct authorized organization UUIDs in ascending order.</param>
public sealed record StaffGrantScope(
    string Issuer,
    string Subject,
    string Permission,
    IReadOnlyList<string> TenantIds);
