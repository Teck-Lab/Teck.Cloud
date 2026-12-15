namespace Commerce.IntegrationTests.Gateway;

/// <summary>One deterministic signed license envelope served by the fake Licensing endpoint.</summary>
/// <param name="Document">The opaque signed document.</param>
/// <param name="KeyId">The signing key identifier.</param>
/// <param name="Revision">The signed license revision.</param>
/// <param name="ExpiresAt">The envelope expiry instant.</param>
internal sealed record LicenseEnvelopeFixture(string Document, string KeyId, uint Revision, DateTimeOffset ExpiresAt);
