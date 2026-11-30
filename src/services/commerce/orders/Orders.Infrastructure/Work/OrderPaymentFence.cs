using Npgsql;
using NpgsqlTypes;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Work;

/// <summary>
/// Holds a session-level PostgreSQL advisory lock that serializes the provider read and
/// authoritative payment commit for one tenant's order across independently leased jobs.
/// </summary>
public sealed class OrderPaymentFence : IAsyncDisposable
{
    private const string TryAcquireSql = "SELECT pg_try_advisory_lock(hashtextextended(@key, 0));";
    private const string ReleaseSql = "SELECT pg_advisory_unlock(hashtextextended(@key, 0));";
    private const string KeyParameterName = "key";
    private const string TenantParameterName = "tenant";
    private const string OrderParameterName = "order";

    private readonly NpgsqlConnection? _connection;
    private readonly string _key;

    private OrderPaymentFence(NpgsqlConnection? connection, string key)
    {
        _connection = connection;
        _key = key;
    }

    /// <summary>Gets a value indicating whether this instance owns the order-scoped lock.</summary>
    public bool IsHeld => _connection is not null;

    /// <summary>Attempts to acquire the order-scoped payment fence without waiting.</summary>
    /// <param name="dataSource">The Orders data source; the lock uses a dedicated connection outside any transaction.</param>
    /// <param name="tenantId">The explicit tenant id.</param>
    /// <param name="orderId">The order id.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The held fence, or a fence whose <see cref="IsHeld"/> is false when another owner holds the scope.</returns>
    public static Task<OrderPaymentFence> TryAcquireAsync(
        NpgsqlDataSource dataSource,
        string tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return TryAcquireCoreAsync(
            dataSource,
            $"commerce-orders-payment:{tenantId}:{orderId:D}",
            cancellationToken);
    }

    /// <summary>Advances the committed payment fence on the lock-owning connection.</summary>
    /// <param name="tenantId">The explicit tenant id.</param>
    /// <param name="orderId">The order id.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The committed fence version, or null when the order row disappeared.</returns>
    /// <exception cref="InvalidOperationException">The fence is not held.</exception>
    public async Task<long?> AdvanceAsync(
        string tenantId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        if (_connection is not { } connection)
        {
            throw new InvalidOperationException("A payment fence must be held before it can advance.");
        }

        const string AdvanceSql =
            "UPDATE orders.\"Orders\" SET \"PaymentFenceVersion\" = \"PaymentFenceVersion\" + 1, \"UpdatedOn\" = now() " +
            "WHERE \"TenantId\" = @tenant AND \"Id\" = @order AND \"IsDeleted\" = FALSE " +
            "RETURNING \"PaymentFenceVersion\";";
        var command = new NpgsqlCommand(AdvanceSql, connection);
        await using var commandLifetime = command.ConfigureAwait(false);
        _ = command.Parameters.AddWithValue(parameterName: TenantParameterName, parameterType: NpgsqlDbType.Text, value: tenantId);
        _ = command.Parameters.AddWithValue(parameterName: OrderParameterName, parameterType: NpgsqlDbType.Uuid, value: orderId);
        var version = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return version is long value ? value : null;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_connection is not { } connection)
        {
            return;
        }

        try
        {
            var command = new NpgsqlCommand(ReleaseSql, connection);
            await using var commandLifetime = command.ConfigureAwait(false);
            _ = command.Parameters.AddWithValue(
                parameterName: KeyParameterName,
                parameterType: NpgsqlDbType.Text,
                value: _key);
            _ = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (NpgsqlException)
        {
            // A broken session releases all of its advisory locks server-side.
        }
        catch (InvalidOperationException)
        {
            // A connection closed by host shutdown releases its advisory locks.
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<OrderPaymentFence> TryAcquireCoreAsync(
        NpgsqlDataSource dataSource,
        string key,
        CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var acquired = false;
        try
        {
            var command = new NpgsqlCommand(TryAcquireSql, connection);
            await using var commandLifetime = command.ConfigureAwait(false);
            _ = command.Parameters.AddWithValue(
                parameterName: KeyParameterName,
                parameterType: NpgsqlDbType.Text,
                value: key);
            acquired = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }
        finally
        {
            if (!acquired)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }

        return acquired
            ? new OrderPaymentFence(connection: connection, key: key)
            : new OrderPaymentFence(connection: null, key: key);
    }
}
