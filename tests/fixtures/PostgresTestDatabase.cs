using Npgsql;

namespace TestSupport;

/// <summary>A private database cloned from a quiescent, fixture-owned template.</summary>
internal sealed class PostgresTestDatabase : IAsyncDisposable
{
    private readonly string _admin;
    private readonly string _template;

    internal PostgresTestDatabase(string source)
    {
        var builder = new NpgsqlConnectionStringBuilder(source);
        _template = builder.Database ?? throw new ArgumentException("A template database is required.", nameof(source));
        builder.Database = Name;
        ConnectionString = builder.ConnectionString;
        builder.Database = "postgres";
        builder.Pooling = false;
        _admin = builder.ConnectionString;
    }

    internal string ConnectionString { get; }

    internal string Name { get; } = "test_" + Guid.NewGuid().ToString("N");

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var sql = new NpgsqlCommandBuilder();
        var pool = new NpgsqlConnection(ConnectionString);
        await using var lifetime = pool.ConfigureAwait(false);
        NpgsqlConnection.ClearPool(pool);
        await ExecuteAsync("DROP DATABASE IF EXISTS " + sql.QuoteIdentifier(Name) + " WITH (FORCE)", deadline.Token).ConfigureAwait(false);
    }

    internal async Task CreateAsync(CancellationToken cancellationToken)
    {
        using var sql = new NpgsqlCommandBuilder();
        await ExecuteAsync("CREATE DATABASE " + sql.QuoteIdentifier(Name) + " TEMPLATE " + sql.QuoteIdentifier(_template), cancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteAsync(string sql, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_admin);
        await using var lifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
#pragma warning disable CA2100 // Only private CREATE/DROP statements with Npgsql-quoted identifiers reach this method.
        command.CommandText = sql;
#pragma warning restore CA2100
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
