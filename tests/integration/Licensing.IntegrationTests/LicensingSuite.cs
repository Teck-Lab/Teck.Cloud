using Xunit;

namespace Licensing.IntegrationTests;

/// <summary>Shares the real identity provider between the Licensing scenarios.</summary>
[CollectionDefinition(Name)]
public sealed class LicensingSuite : ICollectionFixture<CommerceKeycloakFixture>
{
    /// <summary>The owning service's integration collection.</summary>
    public const string Name = "LicensingIntegration";
}
