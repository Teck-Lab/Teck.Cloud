using Xunit;

namespace SharedKernel.Infrastructure.IntegrationTests;

/// <summary>Keep Chromium navigations clear of other fixtures changing Docker networks.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class KeycloakBrowserGroup
{
    /// <summary>Browser sign-in POSTs can fail with ERR_NETWORK_CHANGED and cannot be safely replayed.</summary>
    public const string Name = "Keycloak browser";

    private KeycloakBrowserGroup()
    {
    }
}
