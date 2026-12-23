using Xunit;

namespace CustomerGateway.IntegrationTests;

/// <summary>Shares the disposable Keycloak realm between customer edge tests.</summary>
[CollectionDefinition(Name)]
public sealed class CustomerGatewaySuite : ICollectionFixture<CommerceKeycloakFixture>
{
    /// <summary>The collection name for customer gateway tests that need real Keycloak.</summary>
    public const string Name = "CustomerGatewayIntegration";
}
