using Commerce.IntegrationTests.Infrastructure;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Proves both real hosts start and restart on migrated databases with restricted, non-owner logins that cannot perform DDL.</summary>
/// <param name="keycloak">The shared disposable identity provider used for the real private hosts.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed class CommerceRestrictedLoginTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Restricted runtime logins start and restart both hosts without catalog or migration-history drift.</summary>
    /// <returns>The restricted startup and restart assertion task.</returns>
    [Fact]
    public async Task RestrictedRuntimeLoginsStartAndRestartWithoutDdlOrSchemaDrift()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartDependenciesAsync(keycloak, cancellationToken).ConfigureAwait(true);
        await stack.ProvisionStoresAsync(cancellationToken).ConfigureAwait(true);
        var orders = await CommerceRuntimeStore.CreateAsync(stack.Postgres.Orders, cancellationToken).ConfigureAwait(true);
        var licensing = await CommerceRuntimeStore.CreateAsync(stack.Postgres.Licensing, cancellationToken).ConfigureAwait(true);
        await stack.StartOrdersHostAsync(cancellationToken, orders.Connection).ConfigureAwait(true);
        await stack.StartLicensingHostAsync(cancellationToken, licensing.Connection).ConfigureAwait(true);
        await orders.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        await licensing.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        await stack.Orders.RestartAsync(cancellationToken).ConfigureAwait(true);
        await stack.Licensing.RestartAsync(cancellationToken).ConfigureAwait(true);
        await orders.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        await licensing.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
    }
}
