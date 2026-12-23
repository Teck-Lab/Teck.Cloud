using Npgsql;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Starts three PostgreSQL servers and migrates the Orders write database once per checkout suite.</summary>
public sealed class OrdersDatabaseFixture : IAsyncLifetime
{
    internal CommercePostgresFixture Template { get; } = new(provisionDedicatedStandby: false, ordersOnly: true);

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        await Template.InitializeAsync().ConfigureAwait(false);
        await OrdersHarness.MigrateAsync(Template, TestContext.Current.CancellationToken).ConfigureAwait(false);
        foreach (var endpoint in new[] { Template.Orders, Template.SharedTarget, Template.DedicatedTarget })
        {
            var connection = new NpgsqlConnection(endpoint.ConnectionString);
            await using var lifetime = connection.ConfigureAwait(false);
            NpgsqlConnection.ClearPool(connection);
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => Template.DisposeAsync();
}
