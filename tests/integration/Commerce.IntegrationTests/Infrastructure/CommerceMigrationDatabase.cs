using System.Diagnostics;
using System.Globalization;
using Npgsql;
using Shouldly;
using Teck.Cloud.Commerce.Licensing.Host;
using Teck.Cloud.Commerce.Orders.Host;

namespace Commerce.IntegrationTests.Infrastructure;

internal sealed class CommerceMigrationDatabase(PostgresEndpoint endpoint, bool orders, string? configuredSchema, CancellationToken token) : IAsyncDisposable
{
    private const string Reference = "DO $seed$ BEGIN EXECUTE format($ddl$ " + CommerceMessagingStoreSql.Current + " $ddl$, 'reference'); END $seed$;";
    private const string Seed = "DO $seed$ BEGIN EXECUTE format($ddl$ " + CommerceMessagingStoreSql.Prior + " $ddl$, current_setting('fixture.target')); END $seed$; " +
        "INSERT INTO wolverine_incoming_envelopes(id,status,owner_id,body,message_type,keep_until) VALUES(gen_random_uuid(),'Handled',0,decode('00ff30','hex'),'HandledEvent',now()+interval '1 day'); " +
        "INSERT INTO wolverine_outgoing_envelopes(id,owner_id,destination,body,message_type) VALUES(gen_random_uuid(),0,'rabbitmq://queue/event',decode('ff00','hex'),'PendingEvent'); " +
        "INSERT INTO wolverine_dead_letters(id,body,message_type,exception_type,exception_message,replayable,replay_count) VALUES(gen_random_uuid(),decode('0100fe','hex'),'FailedEvent','Validation','Rejected',true,3);";

    private const string OrdersRow = "INSERT INTO orders.\"Baskets\" (\"Id\",\"CreatedAt\",\"IsDeleted\",\"TenantId\",\"SubjectId\",\"Revision\",\"AddOnCodesCsv\") " +
        "VALUES (gen_random_uuid(),now(),false,'history-witness','customer',12,'support');";

    private const string LicensingRow = "INSERT INTO licensing.license_generations (id,tenant_id,order_id,subscription_id,desired_revision,license_revision,fence,updated_at) " +
        "VALUES (gen_random_uuid(),'history-witness',gen_random_uuid(),gen_random_uuid(),12,15,7,now());";

    private const string Rows = "SELECT jsonb_build_array(" +
        "(SELECT jsonb_agg(jsonb_build_array(i.xmin, to_jsonb(i) - 'group_id') ORDER BY i.id) FROM wolverine_incoming_envelopes i)," +
        "(SELECT jsonb_agg(jsonb_build_array(o.xmin, to_jsonb(o)) ORDER BY o.id) FROM wolverine_outgoing_envelopes o)," +
        "(SELECT jsonb_agg(jsonb_build_array(d.xmin, to_jsonb(d) - 'saga_id' - 'tag') ORDER BY d.id) FROM wolverine_dead_letters d))::text";

    private const string Catalog = "WITH objects AS (SELECT * FROM pg_class WHERE relnamespace = to_regnamespace($1)), signatures AS (" +
        "SELECT concat(relkind, ':', relname) AS item FROM objects UNION ALL " +
        "SELECT concat(c.relname, ':', a.attnum, ':', a.attname, ':', format_type(atttypid, atttypmod), ':', attnotnull, ':', pg_get_expr(adbin,adrelid)) " +
        "FROM objects c JOIN pg_attribute a ON c.oid=attrelid LEFT JOIN pg_attrdef ON adrelid=c.oid AND adnum=a.attnum " +
        "WHERE c.relkind='r' AND a.attnum>0 AND NOT a.attisdropped UNION ALL " +
        "SELECT concat(relname, ':', conname, ':', pg_get_constraintdef(k.oid)) FROM objects JOIN pg_constraint k ON conrelid=objects.oid UNION ALL " +
        "SELECT pg_get_indexdef(indexrelid) FROM objects JOIN pg_index ON indexrelid=oid UNION ALL " +
        "SELECT concat(relname, ':', to_jsonb(s) - 'seqrelid') FROM objects JOIN pg_sequence s ON seqrelid=oid) " +
        "SELECT string_agg(replace(item,$1 || '.', ''), E'\\n' ORDER BY item) FROM signatures";

    private const string Marker = "SELECT col_description(attrelid,attnum) FROM pg_attribute WHERE attrelid=to_regclass($1 || '.wolverine_incoming_envelopes') AND attname='group_id' AND NOT attisdropped";
    private const string Wait = "SELECT ddl.pid FROM pg_stat_activity ddl " +
        "JOIN pg_locks inbox ON inbox.pid=ddl.pid AND inbox.granted AND inbox.mode='AccessExclusiveLock' AND inbox.relation=to_regclass($1 || '.wolverine_incoming_envelopes') " +
        "JOIN pg_locks dead ON dead.pid=ddl.pid AND NOT dead.granted AND dead.mode='AccessExclusiveLock' AND dead.relation=to_regclass($1 || '.wolverine_dead_letters') " +
        "JOIN pg_locks held ON held.pid=ddl.pid AND held.granted AND held.locktype='advisory' " +
        "WHERE ddl.datname=current_database() AND ddl.application_name='migration-first' AND ddl.wait_event_type='Lock' " +
        "AND (NOT $2 OR EXISTS (SELECT FROM pg_stat_activity other JOIN pg_locks waiter ON waiter.pid=other.pid " +
        "WHERE other.datname=current_database() AND other.application_name='migration-second' AND other.wait_event_type='Lock' " +
        "AND NOT waiter.granted AND waiter.locktype='advisory' AND waiter.classid=held.classid AND waiter.objid=held.objid " +
        "AND ddl.pid=ANY(pg_blocking_pids(other.pid))))";

    private const string WaitingForOwner = " FROM pg_locks b JOIN pg_locks w USING (locktype, database, classid, objid, objsubid) " +
        "JOIN pg_stat_activity a ON a.pid=w.pid " +
        "WHERE b.pid=$1 AND b.locktype='advisory' AND b.granted AND NOT w.granted " +
        "AND a.datname=current_database() AND a.wait_event_type='Lock' ";

    private const string WaitingOwners = "SELECT count(DISTINCT a.application_name) = $2" + WaitingForOwner +
        "AND a.application_name IN ('migration-first','migration-second')";

    private const string WaitingInProcess = "SELECT a.pid" + WaitingForOwner + "AND a.application_name=$2";
    private const string MigrationDisconnected = "SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE pid=$1) " +
        "AND NOT EXISTS (SELECT FROM pg_locks WHERE pid=$1)";

    private const string NoBackfill = "SELECT (NOT EXISTS (SELECT FROM wolverine_incoming_envelopes WHERE group_id IS NOT NULL) " +
        "AND NOT EXISTS (SELECT FROM wolverine_dead_letters WHERE saga_id IS NOT NULL OR tag IS NOT NULL))::text";

    private readonly string _connection = new NpgsqlConnectionStringBuilder(endpoint.AdminConnectionString)
    {
        Database = configuredSchema is null ? "migration_primary" : "migration_custom",
        Pooling = false,
        CommandTimeout = 35,
    }.ConnectionString;

    internal string Schema => configuredSchema ?? (orders ? "orders_messaging" : "licensing_messages");

    internal string Owner => orders ? "orders" : "licensing";

    internal string HistoryEntry => MigrationId + ":" + Microsoft.EntityFrameworkCore.Infrastructure.ProductInfo.GetVersion();

    internal string MigrationId => orders ? "20261217000000_AddOrdersMessagingCompatibility" : "20261217000000_AddLicensingMessagingCompatibility";

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var connection = new NpgsqlConnection(endpoint.AdminConnectionString);
        await using var lifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cleanup.Token).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = "DROP DATABASE migration_primary WITH (FORCE)";
        if (configuredSchema is not null)
        {
            command.CommandText = "DROP DATABASE migration_custom WITH (FORCE)";
        }

        _ = await command.ExecuteNonQueryAsync(cleanup.Token).ConfigureAwait(false);
    }

    internal async Task CreateAsync()
    {
        var connection = new NpgsqlConnection(endpoint.AdminConnectionString);
        await using var lifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(token).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = "CREATE DATABASE migration_primary";
        if (configuredSchema is not null)
        {
            command.CommandText = "CREATE DATABASE migration_custom";
        }

        _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        await ExecuteAsync(static sql => sql.CommandText = Reference).ConfigureAwait(false);
    }

    internal CommerceMigrationProcess Start(
        string name,
        string? schema,
        string? readConnection = null,
        string? searchPath = null,
        Action<ProcessStartInfo>? configure = null) =>
        new(
            searchPath is null ? _connection : new NpgsqlConnectionStringBuilder(_connection) { SearchPath = searchPath }.ConnectionString,
            readConnection ?? endpoint.ConnectionString,
            orders,
            schema,
            name,
            configure);

    internal CommerceMigrationProcess StartSibling() => new(_connection, endpoint.ConnectionString, !orders, schema: null, "migration-sibling", configure: null);

    internal async Task MigrateAsync(string? rejection = null, string? searchPath = null)
    {
        using var process = Start("migration-serial", configuredSchema, searchPath: searchPath);
        await process.ExpectExitAsync(rejection, token).ConfigureAwait(false);
    }

    internal Task MigrateInProcessAsync(string application, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnectionStringBuilder(_connection) { ApplicationName = application }.ConnectionString;
        return orders
            ? OrdersHost.MigrateAsync(["--migrate", "--ConnectionStrings:orders=" + connection, "--CommerceOrders:MessagingSchema=" + Schema], cancellationToken)
            : LicensingHost.MigrateAsync(["--migrate", "--ConnectionStrings:LicensingWrite=" + connection], cancellationToken);
    }

    internal async Task SeedPriorAsync()
    {
        await MigrateAsync().ConfigureAwait(false);
        await ExecuteAsync(sql =>
        {
            sql.CommandText = "DELETE FROM public.\"__EFMigrationsHistory\" WHERE \"MigrationId\"=@id; " +
                "DO $seed$ BEGIN EXECUTE format('DROP SCHEMA %I CASCADE', current_setting('fixture.target')); END $seed$;";
            _ = sql.Parameters.AddWithValue("id", MigrationId);
        }).ConfigureAwait(false);
        await SeedAsync(Schema).ConfigureAwait(false);
    }

    internal Task SeedAsync(string schema) => ExecuteAsync(static sql => sql.CommandText = Seed, schema);

    internal Task SeedBusinessAsync() => orders
        ? ExecuteAsync(static sql => sql.CommandText = OrdersRow)
        : ExecuteAsync(static sql => sql.CommandText = LicensingRow);

    internal Task MoveHistoryAndSeedBusinessAsync() => orders
        ? ExecuteAsync(static sql => sql.CommandText = "ALTER TABLE public.\"__EFMigrationsHistory\" SET SCHEMA orders; " + OrdersRow)
        : ExecuteAsync(static sql => sql.CommandText = "ALTER TABLE public.\"__EFMigrationsHistory\" SET SCHEMA licensing; " + LicensingRow);

    internal Task CopyHistoryToPublicAsync() => ExecuteAsync(
        static sql => sql.CommandText = "CREATE TABLE public.\"__EFMigrationsHistory\" AS SELECT * FROM \"__EFMigrationsHistory\"",
        Owner);

    internal async Task ExecuteAsync(Action<NpgsqlCommand> configure, string? schema = null)
    {
        var connection = await OpenAsync(schema).ConfigureAwait(false);
        await using var lifetime = connection.ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        configure(command);
        _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    internal async Task<NpgsqlConnection> OpenAsync(string? schema = null)
    {
        var connection = new NpgsqlConnection(_connection);
        await connection.OpenAsync(token).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        command.CommandText = "SELECT set_config('fixture.target', $1, false), set_config('search_path', quote_ident($1) || ',public', false)";
        _ = command.Parameters.AddWithValue(schema ?? Schema);
        _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        return connection;
    }

    internal async Task WaitForOwnersAsync(int blocker, int expected)
    {
        var connection = await OpenAsync().ConfigureAwait(false);
        await using var lifetime = connection.ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = WaitingOwners;
        _ = command.Parameters.AddWithValue(blocker);
        _ = command.Parameters.AddWithValue(expected);
        await BoundedWait.UntilAsync(
            async ct => await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true,
            TimeSpan.FromSeconds(15),
            string.Create(CultureInfo.InvariantCulture, $"Expected {expected} migration processes waiting for the same owner lock."),
            token).ConfigureAwait(false);
    }

    internal async Task<int> WaitForInProcessOwnerAsync(int blocker, string application)
    {
        var connection = await OpenAsync().ConfigureAwait(false);
        await using var lifetime = connection.ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = WaitingInProcess;
        _ = command.Parameters.AddWithValue(blocker);
        _ = command.Parameters.AddWithValue(application);
        int? pid = null;
        await BoundedWait.UntilAsync(
            async ct =>
            {
                pid = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as int?;
                return pid.HasValue;
            },
            TimeSpan.FromSeconds(15),
            "No in-process migration waiting for the owner advisory lock.",
            token).ConfigureAwait(false);
        return pid!.Value;
    }

    internal async Task WaitForMigrationDisconnectAsync(int pid)
    {
        var connection = await OpenAsync().ConfigureAwait(false);
        await using var lifetime = connection.ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = MigrationDisconnected;
        _ = command.Parameters.AddWithValue(pid);
        await BoundedWait.UntilAsync(
            async ct => await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is true,
            TimeSpan.FromSeconds(5),
            "The canceled migration still has a PostgreSQL session or lock.",
            token).ConfigureAwait(false);
    }

    internal async Task<int> WaitForLockAsync(bool second)
    {
        var connection = await OpenAsync().ConfigureAwait(false);
        await using var lifetime = connection.ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = Wait;
        _ = command.Parameters.AddWithValue(Schema);
        _ = command.Parameters.AddWithValue(second);
        object? pid = null;
        await BoundedWait.UntilAsync(
            async ct =>
            {
                pid = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return pid is int;
            },
            TimeSpan.FromSeconds(20),
            $"No in-flight inbox/dead-letter DDL barrier for {Schema} (waiting for advisory contender: {second}).",
            token).ConfigureAwait(false);
        return (int)pid!;
    }

    internal Task<string?> CatalogAsync(string schema) => ReadAsync(static sql => sql.CommandText = Catalog, schema);

    internal Task<string?> HistoryAsync(string historySchema = "public") =>
        ReadAsync(static sql => sql.CommandText = CommerceMessagingStoreSql.HistoryRows + "\"__EFMigrationsHistory\"", searchPath: historySchema);

    internal Task<string?> BusinessRowsAsync() => orders
        ? ReadAsync(static sql => sql.CommandText = "SELECT jsonb_agg(jsonb_build_array(b.xmin, to_jsonb(b)))::text FROM orders.\"Baskets\" b WHERE b.\"TenantId\"='history-witness'")
        : ReadAsync(static sql => sql.CommandText = "SELECT jsonb_agg(jsonb_build_array(g.xmin, to_jsonb(g)))::text FROM licensing.license_generations g WHERE g.tenant_id='history-witness'");

    internal Task<string?> OrderRowsAsync() => orders
        ? ReadAsync(static sql => sql.CommandText = "SELECT jsonb_agg(jsonb_build_object(" +
            "'id', o.\"Id\", 'offerId', o.\"OfferId\", 'tier', o.\"Tier\", 'productFamilyId', o.\"ProductFamilyId\", " +
            "'revision', o.\"Revision\", 'approvalStatus', o.\"ApprovalStatus\", 'approvalActorId', o.\"ApprovalActorId\", " +
            "'approvalReason', o.\"ApprovalReason\") ORDER BY o.\"Id\")::text FROM orders.\"Orders\" o")
        : throw new NotSupportedException("Order rows are owned by the Orders migration database.");

    internal Task<string?> SnapshotAsync() => ReadAsync(static sql => sql.CommandText = CommerceMessagingStoreSql.CatalogSnapshot);

    internal Task<string?> MarkerAsync(string schema) => ReadAsync(static sql => sql.CommandText = Marker, schema);

    internal Task<string?> HistoryTableAsync(string historySchema = "public") =>
        ReadAsync(static sql => sql.CommandText = "SELECT to_regclass(format('%I.\"__EFMigrationsHistory\"', $1))::text", historySchema);

    internal Task<string?> BusinessSchemaAsync() => SchemaAsync(Owner);

    internal Task<string?> SchemaAsync(string schema) => ReadAsync(static sql => sql.CommandText = "SELECT to_regnamespace($1)::text", schema);

    internal async Task<string> RowsAsync(string schema)
    {
        var rows = await ReadAsync(static sql => sql.CommandText = Rows, searchPath: schema).ConfigureAwait(false);
        _ = rows.ShouldNotBeNull();
        rows.ShouldContain("HandledEvent");
        rows.ShouldContain("PendingEvent");
        rows.ShouldContain("Rejected");
        return rows;
    }

    internal async Task AssertCurrentAsync(string historySchema = "public")
    {
        var expected = await CatalogAsync("reference").ConfigureAwait(false);
        expected.ShouldNotBeNullOrEmpty();
        (await CatalogAsync(Schema).ConfigureAwait(false)).ShouldBe(expected);
        (await MarkerAsync(Schema).ConfigureAwait(false)).ShouldBe($"teck.cloud.messaging-schema:{Owner}:{MigrationId}:{Schema}");
        (await ReadAsync(static sql => sql.CommandText = "SELECT count(*)::text FROM pg_description WHERE description LIKE 'teck.cloud.messaging-schema:%'").ConfigureAwait(false)).ShouldBe("1");
        (await ReadAsync(static sql => sql.CommandText = NoBackfill, searchPath: Schema).ConfigureAwait(false)).ShouldBe("true");
        var history = await HistoryAsync(historySchema).ConfigureAwait(false);
        _ = history.ShouldNotBeNull();
        history.ShouldContain(orders ? "20261127000000_InitialOrders" : "20261127120000_InitialLicensing");
        if (orders)
        {
            history.ShouldContain("20261216000000_AddOrderProductFamily");
        }

        history.Split(',').Count(row => string.Equals(row, HistoryEntry, StringComparison.Ordinal)).ShouldBe(1);
    }

    private async Task<string?> ReadAsync(Action<NpgsqlCommand> configure, string? parameter = null, string searchPath = "public")
    {
        var connection = await OpenAsync(searchPath).ConfigureAwait(false);
        await using var lifetime = connection.ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        configure(command);
        if (parameter is not null)
        {
            _ = command.Parameters.AddWithValue(parameter);
        }

        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) as string;
    }
}
