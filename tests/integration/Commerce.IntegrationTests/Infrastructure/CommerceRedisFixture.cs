using Integration.Containers;
using Xunit;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Isolated standalone Redis for both gateways' validated tenant directory.</summary>
public sealed class CommerceRedisFixture : IAsyncLifetime
{
    private TestRedis _container = null!;

    /// <summary>Gets the StackExchange.Redis standalone connection string.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    internal string ContainerId => _container.Container.Id;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        _container = new TestRedis();
        await _container.StartAsync(deadline.Token).ConfigureAwait(false);
        ConnectionString = _container.GetConnectionString();
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }
}
