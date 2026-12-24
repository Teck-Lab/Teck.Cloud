using System.Globalization;
using Testcontainers.Redis;
using Xunit;

namespace Commerce.TestSupport;

/// <summary>Isolated standalone Redis for both gateways' validated tenant directory.</summary>
public sealed class CommerceRedisFixture : IAsyncLifetime
{
    private const int DatabaseCount = 128;
    private string? _serverId;
    private int _database;
    private RedisContainer _container = null!;

    /// <summary>Gets the StackExchange.Redis standalone connection string.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    internal string ContainerId => _serverId ?? _container.Id;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        if (_serverId is not null)
        {
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        _container = new RedisBuilder("redis:8-alpine")
            .WithCommand("redis-server", "--databases", DatabaseCount.ToString(CultureInfo.InvariantCulture))
            .Build();
        await _container.StartAsync(deadline.Token).ConfigureAwait(false);
        ConnectionString = _container.Hostname + ":" + _container.GetMappedPublicPort(6379);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal CommerceRedisFixture CreateDatabase()
    {
        var index = Interlocked.Increment(ref _database);
        if (index >= DatabaseCount)
        {
            throw new InvalidOperationException("The checkout fixture ran out of Redis databases.");
        }

        // Logical databases isolate keys, but pub/sub channels are shared across the server.
        return new CommerceRedisFixture
        {
            _serverId = ContainerId,
            ConnectionString = string.Create(CultureInfo.InvariantCulture, $"{ConnectionString},defaultDatabase={index},channelPrefix=test_{index}_"),
        };
    }
}
