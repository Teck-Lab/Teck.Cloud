using Xunit;

// Independent test classes share only the provisioned identity provider.
[assembly: AssemblyFixture(typeof(CommerceKeycloakFixture))]

namespace Licensing.IntegrationTests;

/// <summary>Role mutations must never overlap token requests from other Licensing tests.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class LicensingSuite;
