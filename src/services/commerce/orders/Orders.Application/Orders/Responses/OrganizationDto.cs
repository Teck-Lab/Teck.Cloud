namespace Teck.Cloud.Commerce.Orders.Application.Orders.Responses;

/// <summary>One active customer organization resolved from the authoritative directory.</summary>
/// <param name="TenantId">Canonical customer organization UUID.</param>
/// <param name="DisplayName">Canonical organization display name.</param>
public sealed record OrganizationDto(string TenantId, string DisplayName);
