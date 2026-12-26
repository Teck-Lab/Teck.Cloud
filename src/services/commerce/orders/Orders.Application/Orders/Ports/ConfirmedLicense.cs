namespace Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

/// <summary>Validated customer license returned by Licensing.</summary>
/// <param name="Document">Opaque signed license.</param>
/// <param name="KeyId">Signing key identifier.</param>
/// <param name="Revision">License revision.</param>
/// <param name="ExpiresAt">Expiry time in UTC.</param>
public sealed record ConfirmedLicense(string Document, string KeyId, uint Revision, DateTime ExpiresAt);
