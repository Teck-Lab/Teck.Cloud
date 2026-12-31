namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>The last returned organization position for a name search continuation.</summary>
/// <param name="DisplayName">The canonical display name of the last returned organization.</param>
/// <param name="TenantId">The canonical tenant UUID of the last returned organization.</param>
public sealed record StaffSearchCursorPosition(string DisplayName, string TenantId);
