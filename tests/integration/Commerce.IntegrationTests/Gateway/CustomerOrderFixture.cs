namespace Commerce.IntegrationTests.Gateway;

/// <summary>One deterministic public customer order projection used by the HTTP fake.</summary>
/// <param name="OrderId">The order identifier.</param>
/// <param name="SubscriptionId">The subscription identifier.</param>
/// <param name="Tier">The database tier spelling.</param>
/// <param name="AddOnCodes">The selected add-on codes.</param>
/// <param name="Status">The public order status spelling.</param>
/// <param name="Revision">The public order revision.</param>
/// <param name="DesiredRevision">The private desired generation, or null when absent.</param>
/// <param name="CreatedAt">The creation instant.</param>
/// <param name="UpdatedAt">The last update instant.</param>
/// <param name="AmountMinor">The immutable total in minor units.</param>
/// <param name="Currency">The ISO currency code.</param>
internal sealed record CustomerOrderFixture(
    Guid OrderId,
    Guid SubscriptionId,
    string Tier,
    IReadOnlyList<string> AddOnCodes,
    string Status,
    uint Revision,
    uint? DesiredRevision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long AmountMinor,
    string Currency);
