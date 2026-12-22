using Commerce.IntegrationTests.Infrastructure;
using Npgsql;
using Shouldly;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Exercises the two migration executables against isolated, existing PostgreSQL primaries.</summary>
/// <param name="postgres">Class-owned real PostgreSQL servers.</param>
public sealed class CommerceMessagingSchemaMigrationTests(CommercePostgresFixture postgres) : IClassFixture<CommercePostgresFixture>
{
    private const string Custom = "regional_orders";
    private const string Rejected = "messaging catalog";

    /// <summary>Fresh stores exactly match the frozen catalog and stay bound across reruns.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <param name="schema">Optional Orders schema override.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, Custom)]
    public async Task FreshPrimaryBindsExactlyOnce(bool orders, string? schema)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        var read = orders ? postgres.Orders.ConnectionString : postgres.Licensing.ConnectionString;
        var standby = postgres.DedicatedStandby.ConnectionString;
        var readBefore = await Db.TextAsync(read, CommerceMessagingStoreSql.CatalogSnapshot, deadline.Token).ConfigureAwait(true);
        var standbyBefore = await WaitForTextAsync(standby, CommerceMessagingStoreSql.CatalogSnapshot, deadline.Token).ConfigureAwait(true);
        var unrelated = await database.CatalogAsync("reference").ConfigureAwait(true);
        await database.MigrateAsync().ConfigureAwait(true);
        await AssertNoOpAsync(database).ConfigureAwait(true);
        using var withStandby = database.Start("migration-standby", schema, standby);
        await withStandby.ExpectExitAsync(rejection: null, deadline.Token).ConfigureAwait(true);
        (await Db.TextAsync(read, CommerceMessagingStoreSql.CatalogSnapshot, deadline.Token).ConfigureAwait(true)).ShouldBe(readBefore);
        (await Db.TextAsync(standby, CommerceMessagingStoreSql.CatalogSnapshot, deadline.Token).ConfigureAwait(true)).ShouldBe(standbyBefore);
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
        if (schema is not null)
        {
            using var retarget = database.Start("migration-retarget", schema: null);
            await retarget.ExpectExitAsync(Rejected, deadline.Token).ConfigureAwait(true);
            (await database.CatalogAsync("orders_messaging").ConfigureAwait(true)).ShouldBeNull();
            await database.AssertCurrentAsync().ConfigureAwait(true);
        }

        var history = await database.HistoryAsync().ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = "COMMENT ON COLUMN wolverine_incoming_envelopes.group_id IS 'wrong-owner'").ConfigureAwait(true);
        await database.MigrateAsync(Rejected).ConfigureAwait(true);
        (await database.MarkerAsync(database.Schema).ConfigureAwait(true)).ShouldBe("wrong-owner");
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
    }

    /// <summary>Invalid explicit targets must not silently provision the default or run business migrations.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task InvalidSchemaFailsBeforeAnyDdl()
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders: true, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        foreach (var target in new[] { string.Empty, "BadName", "x.y", "a\"b", new string('a', 64) })
        {
            using var process = database.Start("migration-invalid", target);
            await process.ExpectExitAsync("CommerceOrders:MessagingSchema", deadline.Token).ConfigureAwait(true);
        }

        (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
    }

    /// <summary>Unknown predecessors and expanded-but-unbound targets fail before any DDL.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DriftIsNeverRepaired(bool orders)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        var unrelated = await database.CatalogAsync("reference").ConfigureAwait(true);
        await database.SeedAsync(database.Schema).ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = "ALTER TABLE wolverine_dead_letters ALTER COLUMN message_type TYPE text").ConfigureAwait(true);
        await AssertRejectedAsync(database).ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = "ALTER TABLE wolverine_dead_letters ALTER COLUMN message_type TYPE varchar; DROP INDEX idx_wolverine_dead_letters_failure_group").ConfigureAwait(true);
        await AssertRejectedAsync(database).ConfigureAwait(true);
        await database.ExecuteAsync(static sql => sql.CommandText = "DO $seed$ BEGIN EXECUTE format('DROP SCHEMA %I CASCADE', current_setting('fixture.target')); EXECUTE format($ddl$ " +
            CommerceMessagingStoreSql.Current + " $ddl$, current_setting('fixture.target')); END $seed$;").ConfigureAwait(true);
        await AssertRejectedAsync(database).ConfigureAwait(true);
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
    }

    /// <summary>Cancels a real blocked ALTER after the inbox lock, then retries from the exact predecessor.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedExpansionRollsBackAndCanBeRetried(bool orders)
    {
        using var deadline = Deadline();
        var database = await CreateAsync(orders, schema: null, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedPriorAsync().ConfigureAwait(true);
        var prior = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        var unrelated = await database.CatalogAsync("reference").ConfigureAwait(true);
        var history = await database.HistoryAsync().ConfigureAwait(true);
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var barrier = await BlockAsync(database, deadline.Token).ConfigureAwait(true);
        await using (barrier.ConfigureAwait(true))
        {
            using var process = database.Start("migration-first", schema: null);
            var pid = await database.WaitForLockAsync(second: false).ConfigureAwait(true);
            await database.ExecuteAsync(sql =>
            {
                sql.CommandText = "SELECT pg_cancel_backend($1)";
                _ = sql.Parameters.AddWithValue(pid);
            }).ConfigureAwait(true);
            await process.ExpectExitAsync("57014", deadline.Token).ConfigureAwait(true);
            (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(prior);
            (await database.MarkerAsync(database.Schema).ConfigureAwait(true)).ShouldBeNull();
            (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
            (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
            (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        }

        await database.MigrateAsync().ConfigureAwait(true);
        await AssertNoOpAsync(database).ConfigureAwait(true);
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history + "," + database.MigrationId + ":10.0.15");
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
    }

    /// <summary>Independent processes contend on the owner lock even for two different eligible Orders schemas.</summary>
    /// <param name="orders">Whether to use Orders instead of Licensing.</param>
    /// <param name="differentTargets">Whether the second process requests the other eligible schema.</param>
    /// <returns>The verification task.</returns>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ConcurrentProcessesSerializeBeforeCatalogPreflight(bool orders, bool differentTargets)
    {
        using var deadline = Deadline();
        var schema = differentTargets ? Custom : null;
        var database = await CreateAsync(orders, schema, deadline.Token).ConfigureAwait(true);
        await using var lifetime = database.ConfigureAwait(true);
        await database.SeedPriorAsync().ConfigureAwait(true);
        var rows = await database.RowsAsync(database.Schema).ConfigureAwait(true);
        var history = await database.HistoryAsync().ConfigureAwait(true);
        string? losingCatalog = null;
        string? losingRows = null;
        if (differentTargets)
        {
            await database.SeedAsync("orders_messaging").ConfigureAwait(true);
            losingCatalog = await database.CatalogAsync("orders_messaging").ConfigureAwait(true);
            losingRows = await database.RowsAsync("orders_messaging").ConfigureAwait(true);
        }

        var unrelated = await database.CatalogAsync("reference").ConfigureAwait(true);
        var barrier = await BlockAsync(database, deadline.Token).ConfigureAwait(true);
        await using var blocker = barrier.ConfigureAwait(true);
        var owner = await database.OpenAsync().ConfigureAwait(true);
        await using var ownerLifetime = owner.ConfigureAwait(true);
        var command = owner.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(true);
        command.CommandText = "SELECT pg_advisory_lock(hashtextextended('teck.cloud.messaging-migration:' || $1 || ':' || current_database(), 0))";
        _ = command.Parameters.AddWithValue(orders ? "orders" : "licensing");
        _ = await command.ExecuteNonQueryAsync(deadline.Token).ConfigureAwait(true);
        using var first = database.Start("migration-first", schema);
        await database.WaitForOwnersAsync(owner.ProcessID, 1).ConfigureAwait(true);
        using var second = database.Start("migration-second", schema: null);
        await database.WaitForOwnersAsync(owner.ProcessID, 2).ConfigureAwait(true);
        await owner.CloseAsync().ConfigureAwait(true);
        _ = await database.WaitForLockAsync(second: true).ConfigureAwait(true);
        await barrier.CloseAsync().ConfigureAwait(true);
        await first.ExpectExitAsync(rejection: null, deadline.Token).ConfigureAwait(true);
        await second.ExpectExitAsync(differentTargets ? Rejected : null, deadline.Token).ConfigureAwait(true);
        (await database.CatalogAsync("reference").ConfigureAwait(true)).ShouldBe(unrelated);
        await AssertNoOpAsync(database).ConfigureAwait(true);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history + "," + database.MigrationId + ":10.0.15");
        (await database.RowsAsync(database.Schema).ConfigureAwait(true)).ShouldBe(rows);
        if (differentTargets)
        {
            (await database.CatalogAsync("orders_messaging").ConfigureAwait(true)).ShouldBe(losingCatalog);
            (await database.MarkerAsync("orders_messaging").ConfigureAwait(true)).ShouldBeNull();
            (await database.RowsAsync("orders_messaging").ConfigureAwait(true)).ShouldBe(losingRows);
        }
    }

    private static CancellationTokenSource Deadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        return deadline;
    }

    private static async Task<NpgsqlConnection> BlockAsync(CommerceMigrationDatabase database, CancellationToken token)
    {
        var connection = await database.OpenAsync().ConfigureAwait(true);
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(true);
        command.CommandText = "BEGIN; LOCK TABLE wolverine_dead_letters IN ACCESS SHARE MODE";
        _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(true);
        return connection;
    }

    private static async Task AssertRejectedAsync(CommerceMigrationDatabase database)
    {
        var before = await database.CatalogAsync(database.Schema).ConfigureAwait(true);
        await database.MigrateAsync(Rejected).ConfigureAwait(true);
        (await database.BusinessSchemaAsync().ConfigureAwait(true)).ShouldBeNull();
        (await database.CatalogAsync(database.Schema).ConfigureAwait(true)).ShouldBe(before);
    }

    private static async Task AssertNoOpAsync(CommerceMigrationDatabase database)
    {
        await database.AssertCurrentAsync().ConfigureAwait(true);
        var history = await database.HistoryAsync().ConfigureAwait(true);
        var snapshot = await database.SnapshotAsync().ConfigureAwait(true);
        await database.MigrateAsync().ConfigureAwait(true);
        await database.AssertCurrentAsync().ConfigureAwait(true);
        (await database.SnapshotAsync().ConfigureAwait(true)).ShouldBe(snapshot);
        (await database.HistoryAsync().ConfigureAwait(true)).ShouldBe(history);
    }

    private static async Task<string> WaitForTextAsync(
        string connectionString,
        string sql,
        CancellationToken cancellationToken)
    {
        string? text = null;
        await BoundedWait.UntilAsync(
            async token =>
            {
                try
                {
                    text = await Db.TextAsync(connectionString, sql, token).ConfigureAwait(true);
                    return text is not null;
                }
                catch (NpgsqlException)
                {
                    return false;
                }
            },
            TimeSpan.FromSeconds(60),
            "physical standby did not accept reads",
            cancellationToken).ConfigureAwait(true);
        return text!;
    }

    private async Task<CommerceMigrationDatabase> CreateAsync(bool orders, string? schema, CancellationToken token)
    {
        var database = new CommerceMigrationDatabase(orders ? postgres.Orders : postgres.Licensing, orders, schema, token);
        await database.CreateAsync().ConfigureAwait(true);
        return database;
    }
}
