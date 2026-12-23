using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Shares the real identity provider between the Orders integration tests.</summary>
[CollectionDefinition(Name)]
public sealed class OrdersSuite : ICollectionFixture<CommerceKeycloakFixture>
{
    /// <summary>The Orders integration collection name.</summary>
    public const string Name = "OrdersIntegration";
}
