namespace Teck.Cloud.Commerce.Orders.Host.Http.Common;

/// <summary>Canonical customer organization identity returned to authorized Admin staff.</summary>
/// <param name="TenantId">Canonical customer organization UUID.</param>
/// <param name="DisplayName">Canonical organization display name.</param>
public sealed record OrganizationResponse(string TenantId, string DisplayName);
