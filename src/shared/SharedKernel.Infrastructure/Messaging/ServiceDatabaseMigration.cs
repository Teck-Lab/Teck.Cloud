using System.Data.Common;
using JasperFx;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Persistence.Database;
using Wolverine;
using Wolverine.Postgresql;

namespace SharedKernel.Infrastructure.Messaging;

/// <summary>Provisions a service primary without starting the web host, broker or workers.</summary>
public static class ServiceDatabaseMigration
{
    private const string LockKey = "hashtextextended('teck.cloud.messaging-migration:' || @owner || ':' || current_database(), 0)";
    private const string Acquire = "SET lock_timeout = '30000ms'; SELECT pg_advisory_lock(" + LockKey + ");";
    private const string HistoryTable = "__EFMigrationsHistory";
    private const string FindHistory = "SELECT n.nspname, n.nspname = ANY(current_schemas(false)) " +
        "FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace " +
        "WHERE c.relname = @table AND c.relkind IN ('r', 'p') AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'";

    /// <summary>Runs EF business migrations and Wolverine's own storage setup under one service lock.</summary>
    /// <typeparam name="TWrite">Service write model.</typeparam>
    /// <param name="args">Host arguments including the migration switch.</param>
    /// <param name="connectionName">Named primary connection.</param>
    /// <param name="service">Business schema owner.</param>
    /// <param name="legacyHistoryEntry">An existing non-EF history entry accepted for this owner only.</param>
    /// <param name="selectSchema">Resolves the validated runtime message schema.</param>
    /// <param name="configure">Binds the EF provider to the locked session.</param>
    /// <param name="cancellationToken">Migration cancellation.</param>
    /// <returns>The migration task.</returns>
    public static Task RunAsync<TWrite>(
        string[] args,
        string connectionName,
        string service,
        string? legacyHistoryEntry,
        Func<IConfiguration, string> selectSchema,
        Action<DbContextOptionsBuilder, DbConnection, string?> configure,
        CancellationToken cancellationToken)
        where TWrite : WriteDbContext
    {
        ArgumentNullException.ThrowIfNull(selectSchema);
        ArgumentNullException.ThrowIfNull(configure);
        return RunCoreAsync<TWrite>(args, connectionName, service, legacyHistoryEntry, selectSchema, configure, cancellationToken);
    }

    private static async Task RunCoreAsync<TWrite>(
        string[] args,
        string connectionName,
        string service,
        string? legacyHistoryEntry,
        Func<IConfiguration, string> selectSchema,
        Action<DbContextOptionsBuilder, DbConnection, string?> configure,
        CancellationToken cancellationToken)
        where TWrite : WriteDbContext
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Match WebApplication's generic-host bootstrap without registering web hosting services.
        using var configuration = new ConfigurationManager();
        _ = configuration.AddEnvironmentVariables(prefix: "ASPNETCORE_");
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Configuration = configuration,
            Args = [.. args.Where(static arg => !string.Equals(arg, "--migrate", StringComparison.Ordinal))],
        });
        var connectionString = builder.Configuration.GetConnectionString(connectionName)
            ?? throw new InvalidOperationException($"ConnectionStrings:{connectionName} is required.");
        var schema = selectSchema(builder.Configuration);
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
        await using var lifetime = connection.ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await LockAsync(connection, service, cancellationToken).ConfigureAwait(false);

        // Physical close releases the session lock, including on failure or cancellation.
        var historySchema = await ResolveHistorySchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        await CheckTargetAsync(connection, schema, historySchema, cancellationToken).ConfigureAwait(false);
        _ = builder.Services.AddPersistenceFoundation();
        _ = builder.Services.AddDbContext<TWrite>(options => configure(options, connection, historySchema));
        _ = builder.Services.AddWolverine(ExtensionDiscovery.ManualOnly, options =>
        {
            _ = options.Discovery.DisableConventionalDiscovery();
            options.AutoBuildMessageStorageOnStartup = AutoCreate.None;
            options.UseFoundationDurability();
            options.UseFoundationEfTransactions<TWrite>();
            _ = options.PersistMessagesWithPostgresql(connectionString, schema);
        });

        using var host = builder.Build();
        var scope = host.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(false);
        scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var context = scope.ServiceProvider.GetRequiredService<TWrite>();
        var owned = context.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);

        // Previous releases recorded a non-EF marker. Accept it only for its original owner.
        if (legacyHistoryEntry is not null)
        {
            _ = owned.Add(legacyHistoryEntry);
        }

        var applied = await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
        var unknown = applied.FirstOrDefault(id => !owned.Contains(id));
        if (unknown is not null)
        {
            throw new InvalidOperationException($"EF migration '{unknown}' is not owned by service '{service}'.");
        }

        await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        await host.SetupResources(cancellationToken).ConfigureAwait(false);
    }

    private static async Task LockAsync(DbConnection connection, string service, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        command.CommandTimeout = 35;
        command.CommandText = Acquire;
        Bind(command, "owner", service);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task CheckTargetAsync(DbConnection connection, string schema, string? historySchema, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        command.CommandText = "SELECT COALESCE(@history::text, current_schema()) = @schema OR EXISTS (" +
            "SELECT FROM pg_catalog.pg_tables WHERE tablename IN ('wolverine_incoming_envelopes', 'wolverine_outgoing_envelopes') " +
            "AND schemaname <> @schema)";
        Bind(command, "history", (object?)historySchema ?? DBNull.Value);
        Bind(command, "schema", schema);
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
        {
            throw new InvalidOperationException($"Incompatible messaging catalog for '{schema}'.");
        }
    }

    private static void Bind(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        _ = command.Parameters.Add(parameter);
    }

    private static async Task<string?> ResolveHistorySchemaAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        command.CommandText = FindHistory;
        Bind(command, "table", HistoryTable);
        var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var rowsLifetime = rows.ConfigureAwait(false);
        if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var historySchema = rows.GetString(0);
        var visible = rows.GetBoolean(1);
        var duplicate = await rows.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (duplicate, visible) switch
        {
            (true, _) => throw new InvalidOperationException($"Multiple {HistoryTable} tables exist in this database; the migration requires a single history table."),
            (_, false) => throw new InvalidOperationException($"The {HistoryTable} table in schema '{historySchema}' is outside the connection's effective search_path."),
            _ => historySchema,
        };
    }
}
