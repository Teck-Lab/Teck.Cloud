using Xunit;

namespace Licensing.IntegrationTests;

/// <summary>Serializes denial tests that temporarily remove shared Keycloak roles against other Licensing collections.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class LicensingDenialGroup
{
    /// <summary>Identifies the collection that mutates the shared Orders workload role mapping.</summary>
    public const string Name = "Licensing denial";

    private LicensingDenialGroup()
    {
    }
}
