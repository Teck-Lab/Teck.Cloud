using System.Security.Cryptography;
using Npgsql;
using Shouldly;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Restricted service login and pre-start catalog witness on one disposable primary.</summary>
internal sealed class CommerceRuntimeStore
{
    private const string Grants = "SELECT set_config('fixture.password', @password, false); " +
        "DO $grant$ DECLARE target name; BEGIN " +
        "EXECUTE format('CREATE ROLE commerce_runtime LOGIN PASSWORD %L', current_setting('fixture.password')); " +
        "EXECUTE format('REVOKE CREATE, TEMP ON DATABASE %I FROM PUBLIC', current_database()); " +
        "REVOKE CREATE ON SCHEMA public FROM PUBLIC; " +
        "GRANT SELECT ON public.\"__EFMigrationsHistory\" TO commerce_runtime; " +
        "FOR target IN SELECT nspname FROM pg_namespace WHERE nspname IN ('orders', 'licensing', 'orders_messaging', 'licensing_messages') LOOP " +
        "EXECUTE format('GRANT USAGE ON SCHEMA %I TO commerce_runtime', target); " +
        "EXECUTE format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA %I TO commerce_runtime', target); " +
        "EXECUTE format('GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA %I TO commerce_runtime', target); " +
        "END LOOP; " +
        "IF EXISTS (SELECT 1 FROM pg_namespace WHERE nspname = 'orders_authorization') THEN " +
        "GRANT USAGE ON SCHEMA orders_authorization TO commerce_runtime; " +
        "GRANT SELECT ON orders_authorization.\"StaffGrants\" TO commerce_runtime; " +
        "REVOKE ALL ON orders_authorization.\"StaffGrantAudit\" FROM commerce_runtime; " +
        "REVOKE EXECUTE ON FUNCTION orders_authorization.grant_staff_permission(text, text, text, text, text, text) FROM commerce_runtime; " +
        "REVOKE EXECUTE ON FUNCTION orders_authorization.revoke_staff_permission(text, text, text, text, text, text) FROM commerce_runtime; " +
        "REVOKE EXECUTE ON FUNCTION orders_authorization.revoke_staff_subject(text, text, text, text) FROM commerce_runtime; " +
        "END IF; " +
        "END $grant$;";

    private const string DdlPrivileges = "SELECT count(*) FROM pg_namespace WHERE has_schema_privilege(oid, 'CREATE') " +
        "OR has_database_privilege(current_database(), 'CREATE, TEMP') " +
        "OR EXISTS (SELECT FROM pg_class WHERE relowner = current_user::regrole)";

    private readonly string _observer;
    private readonly string _catalog;
    private readonly string _history;

    private CommerceRuntimeStore(string connection, string observer, string catalog, string history)
    {
        Connection = connection;
        _observer = observer;
        _catalog = catalog;
        _history = history;
    }

    internal string Connection { get; }

    internal static async Task<CommerceRuntimeStore> CreateAsync(PostgresEndpoint primary, CancellationToken token)
    {
        var password = RandomNumberGenerator.GetHexString(48);
        var observer = new NpgsqlConnectionStringBuilder(primary.AdminConnectionString) { Pooling = false }.ConnectionString;
        var connection = new NpgsqlConnection(observer);
        await using var lifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(token).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var commandLifetime = command.ConfigureAwait(false);
        command.CommandText = Grants;
        _ = command.Parameters.AddWithValue("password", password);
        _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        var runtime = new NpgsqlConnectionStringBuilder(primary.ConnectionString) { Username = "commerce_runtime", Password = password };
        var probe = new NpgsqlConnectionStringBuilder(runtime.ConnectionString) { Pooling = false };
        (await Db.ScalarAsync(probe.ConnectionString, DdlPrivileges, token).ConfigureAwait(false)).ShouldBe(0);
        var catalog = await Db.TextAsync(observer, CommerceMessagingStoreSql.CatalogSnapshot, token).ConfigureAwait(false);
        var history = await Db.TextAsync(observer, CommerceMessagingStoreSql.History, token).ConfigureAwait(false);
        return new CommerceRuntimeStore(runtime.ConnectionString, observer, catalog.ShouldNotBeNull(), history.ShouldNotBeNull());
    }

    internal async Task AssertUnchangedAsync(CancellationToken token)
    {
        const string sessions = "SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND usename='commerce_runtime'";
        (await Db.ScalarAsync(_observer, sessions, token).ConfigureAwait(false)).ShouldBeGreaterThan(0);
        (await Db.TextAsync(_observer, CommerceMessagingStoreSql.CatalogSnapshot, token).ConfigureAwait(false)).ShouldBe(_catalog);
        (await Db.TextAsync(_observer, CommerceMessagingStoreSql.History, token).ConfigureAwait(false)).ShouldBe(_history);
    }
}
