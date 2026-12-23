using Xunit;

// Independent test classes share only the provisioned identity provider.
[assembly: AssemblyFixture(typeof(CommerceKeycloakFixture))]

namespace Orders.IntegrationTests;

/// <summary>Authority tests invalidate process-wide connection pools during their stale-read proof.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class OrdersSuite;
