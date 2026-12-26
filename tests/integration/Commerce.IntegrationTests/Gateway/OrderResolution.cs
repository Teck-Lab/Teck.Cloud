namespace Commerce.IntegrationTests.Gateway;

/// <summary>The resolved public projection or its fail-closed HTTP problem.</summary>
internal abstract record OrderResolution
{
    /// <summary>A resolved projection; the license is null for any non-active status.</summary>
    /// <param name="Order">The resolved order.</param>
    /// <param name="License">The confirmed license, or null.</param>
    internal sealed record Ok(CustomerOrderFixture Order, LicenseEnvelopeFixture? License) : OrderResolution;

    /// <summary>A sanitized HTTP problem.</summary>
    /// <param name="Status">The HTTP status.</param>
    /// <param name="Code">The stable problem code.</param>
    internal sealed record Failed(int Status, string Code) : OrderResolution;
}
