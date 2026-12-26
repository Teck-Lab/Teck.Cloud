using Xunit;

// Independent test classes share only the provisioned identity provider.
[assembly: AssemblyFixture(typeof(CommerceKeycloakFixture))]

namespace Orders.IntegrationTests;

/// <summary>Keep the authority snapshot and forced reader disconnects isolated.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class OrdersSuite;
