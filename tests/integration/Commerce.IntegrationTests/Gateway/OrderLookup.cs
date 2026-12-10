namespace Commerce.IntegrationTests.Gateway;

/// <summary>One fake private Licensing lookup result.</summary>
/// <param name="Status">The validated outcome.</param>
/// <param name="Envelope">The envelope when <paramref name="Status"/> is success; otherwise null.</param>
internal sealed record OrderLookup(OrderLookupStatus Status, LicenseEnvelopeFixture? Envelope);
