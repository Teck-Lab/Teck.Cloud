using Npgsql;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Owns the isolated checkout suite's servers and prepares its database templates once.</summary>
public sealed class OrdersDatabaseFixture : IAsyncLifetime
{
    internal CommercePostgresFixture Template { get; } = new(provisionDedicatedStandby: false, ordersOnly: true);

    internal CommerceRabbitMqFixture Rabbit { get; } = new();

    internal CommerceRedisFixture Redis { get; } = new();

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(Template.InitializeAsync().AsTask(), Rabbit.InitializeAsync().AsTask(), Redis.InitializeAsync().AsTask()).ConfigureAwait(false);
        await OrdersHarness.MigrateAsync(Template, TestContext.Current.CancellationToken).ConfigureAwait(false);
        foreach (var endpoint in new[] { Template.Orders, Template.SharedTarget, Template.DedicatedTarget })
        {
            var connection = new NpgsqlConnection(endpoint.ConnectionString);
            await using var lifetime = connection.ConfigureAwait(false);
            NpgsqlConnection.ClearPool(connection);
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => CommerceFixtureCleanup.DisposeAsync(Redis, Rabbit, Template);
}
