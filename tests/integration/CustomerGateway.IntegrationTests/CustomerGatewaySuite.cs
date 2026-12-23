using Xunit;

// Independent test classes share only the provisioned identity provider.
[assembly: AssemblyFixture(typeof(CommerceKeycloakFixture))]
