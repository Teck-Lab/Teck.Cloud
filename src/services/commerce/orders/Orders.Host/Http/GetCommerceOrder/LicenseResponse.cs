namespace Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceOrder;

/// <summary>Public license envelope.</summary>
/// <param name="Document">Signed license document.</param>
/// <param name="KeyId">Signing key identifier.</param>
/// <param name="Revision">License revision.</param>
/// <param name="ExpiresAt">Expiration in UTC.</param>
public sealed record LicenseResponse(
    string Document,
    string KeyId,
    uint Revision,
    DateTime ExpiresAt);
