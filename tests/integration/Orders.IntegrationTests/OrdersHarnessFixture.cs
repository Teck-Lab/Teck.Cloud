using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Shares one isolated Orders app lifetime across sequential test cases of a class.</summary>
/// <param name="keycloak">The collection-owned disposable identity provider.</param>
public sealed class OrdersHarnessFixture(CommerceKeycloakFixture keycloak) : IAsyncLifetime
{
    internal OrdersHarness Harness { get; private set; } = null!;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync() =>
        Harness = await OrdersHarness.StartAsync(keycloak, TestContext.Current.CancellationToken).ConfigureAwait(false);

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => Harness is null ? ValueTask.CompletedTask : Harness.DisposeAsync();
}
