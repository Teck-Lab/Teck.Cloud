namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>One active customer organization resolved from the authoritative directory.</summary>
/// <param name="TenantId">The canonical Keycloak organization UUID.</param>
/// <param name="DisplayName">The canonical organization display name.</param>
public sealed record StaffOrganization(string TenantId, string DisplayName);
