using Xunit;

namespace AdminGateway.IntegrationTests;

/// <summary>Shares the disposable Keycloak realm between Admin edge tests.</summary>
[CollectionDefinition(Name)]
public sealed class AdminGatewaySuite : ICollectionFixture<CommerceKeycloakFixture>
{
    /// <summary>The Admin gateway test collection name.</summary>
    public const string Name = "AdminGatewayIntegration";
}
