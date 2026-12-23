using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharedKernel.Core.MultiTenancy;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace SharedKernel.Persistence.Database;

/// <summary>Serializes a service's explicit write-context migration on one PostgreSQL session.</summary>
/// <param name="service">Stable owner key, independent of the requested schema.</param>
/// <param name="migrationId">Service-owned EF history identifier.</param>
/// <param name="schema">Validated messaging schema name.</param>
public abstract class PostgresMessagingMigration(string service, string migrationId, string schema)
{
    private const string LockKey = "hashtextextended('teck.cloud.messaging-migration:' || @owner || ':' || current_database(), 0)";
    private const string Acquire = "SET lock_timeout = '30000ms'; SELECT pg_advisory_lock(" + LockKey + ");";
    private const string Release = "SELECT pg_advisory_unlock(" + LockKey + ");";
    private const string HistoryTable = "__EFMigrationsHistory";
    private const string FindHistory = "SELECT n.nspname, n.nspname = ANY(current_schemas(false)) " +
        "FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace " +
        "WHERE c.relname = @table AND c.relkind IN ('r', 'p') AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'";

    private const string InsertHistory = "DO $history$ BEGIN EXECUTE format(" +
        "'INSERT INTO %I.\"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ($1, $2)', current_setting('teck.history_schema')) " +
        "USING current_setting('teck.history_id'), current_setting('teck.history_version'); END $history$;";

    private string Marker => $"{WolverinePostgresCatalog.MarkerPrefix}{service}:{migrationId}:{schema}";

    private string Schema => schema;

    /// <summary>Applies business migrations and a versioned messaging expansion without starting a runtime.</summary>
    /// <typeparam name="TWrite">Service write context.</typeparam>
    /// <param name="args">CLI settings, including the migration switch.</param>
    /// <param name="connectionName">Named primary connection.</param>
    /// <param name="selectMigration">Resolves the service migration from trusted settings.</param>
    /// <param name="createConnection">Creates the dedicated, non-pooling PostgreSQL session.</param>
    /// <param name="configure">Registers the provider over the existing session and history schema, without retries.</param>
    /// <param name="cancellationToken">Migration cancellation.</param>
    /// <returns>The migration task.</returns>
    /// <exception cref="InvalidOperationException">The write connection is not configured.</exception>
    public static Task RunAsync<TWrite>(
        string[] args,
        string connectionName,
        Func<IConfiguration, PostgresMessagingMigration> selectMigration,
        Func<string, DbConnection> createConnection,
        Action<DbContextOptionsBuilder, DbConnection, string?> configure,
        CancellationToken cancellationToken)
        where TWrite : WriteDbContext
    {
        ArgumentNullException.ThrowIfNull(selectMigration);
        ArgumentNullException.ThrowIfNull(createConnection);
        ArgumentNullException.ThrowIfNull(configure);
        return RunCoreAsync<TWrite>(args, connectionName, selectMigration, createConnection, configure, cancellationToken);
    }

    /// <summary>Sets the service-owned DDL, with the target and binding supplied as SQL parameters.</summary>
    /// <param name="command">The migration transaction command.</param>
    /// <param name="fresh">Whether the schema is absent.</param>
    protected abstract void ConfigureMigration(DbCommand command, bool fresh);

    private static async Task RunCoreAsync<TWrite>(
        string[] args,
        string connectionName,
        Func<IConfiguration, PostgresMessagingMigration> selectMigration,
        Func<string, DbConnection> createConnection,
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
        var migration = selectMigration(builder.Configuration);
        _ = builder.Services.AddPersistenceFoundation();
        _ = builder.Services.AddWolverine(ExtensionDiscovery.ManualOnly, options =>
        {
            _ = options.Discovery.DisableConventionalDiscovery();
            options.AutoBuildMessageStorageOnStartup = JasperFx.AutoCreate.None;
        });
        var connection = createConnection(connectionString);
        await using var lifetime = connection.ConfigureAwait(false);
        await migration.ApplyAsync<TWrite>(builder, connection, configure, cancellationToken).ConfigureAwait(false);
    }

    private static void Bind(DbCommand command, string name, string value)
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

    private async Task ApplyAsync<TWrite>(
        HostApplicationBuilder builder,
        DbConnection connection,
        Action<DbContextOptionsBuilder, DbConnection, string?> configure,
        CancellationToken cancellationToken)
        where TWrite : WriteDbContext
    {
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        command.CommandTimeout = 35;
        command.CommandText = Acquire;
        Bind(command, "owner", service);
        var locked = false;
        try
        {
            _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            locked = true;
            await ApplyLockedAsync<TWrite>(builder, connection, configure, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (locked && connection.State == ConnectionState.Open)
                {
                    command.CommandText = Release;
                    _ = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                // Physical close also releases the lock if acquisition or unlock was interrupted.
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task ApplyLockedAsync<TWrite>(
        HostApplicationBuilder builder,
        DbConnection connection,
        Action<DbContextOptionsBuilder, DbConnection, string?> configure,
        CancellationToken cancellationToken)
        where TWrite : WriteDbContext
    {
        var historySchema = await ResolveHistorySchemaAsync(connection, cancellationToken).ConfigureAwait(false);
        if (historySchema is null)
        {
            // EF creates unqualified history in the first effective schema, even on an existing store.
            var command = connection.CreateCommand();
            await using var lifetime = command.ConfigureAwait(false);
            command.CommandText = "SELECT current_schema() = @schema";
            Bind(command, "schema", schema);
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true)
            {
                throw new InvalidOperationException($"Service '{service}' is refusing to create EF migrations history inside the messaging catalog '{schema}'.");
            }
        }

        // Qualify existing history so a later entry in search_path doesn't get a second table.
        _ = builder.Services.AddDbContextWithWolverineIntegration<TWrite>(options => configure(options, connection, historySchema), Schema);
        using var host = builder.Build();
        var scope = host.Services.CreateAsyncScope();
        await using var scopeLifetime = scope.ConfigureAwait(false);
        scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var context = scope.ServiceProvider.GetRequiredService<TWrite>();
        var businessMigrations = context.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        var before = await InspectAsync(context, businessMigrations, cancellationToken).ConfigureAwait(false);
        if ((await context.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any())
        {
            await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }

        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException("The migration lost its PostgreSQL session.");
        }

        var recordingSchema = await ResolveHistorySchemaAsync(connection, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No {HistoryTable} table exists after applying business migrations.");
        if (before != WolverinePostgresCatalog.State.Current)
        {
            await ExpandAsync(connection, recordingSchema, before == WolverinePostgresCatalog.State.Absent, cancellationToken).ConfigureAwait(false);
        }

        if (await InspectAsync(context, businessMigrations, cancellationToken).ConfigureAwait(false) != WolverinePostgresCatalog.State.Current)
        {
            throw new InvalidOperationException("The messaging migration was not recorded.");
        }
    }

    private async Task<WolverinePostgresCatalog.State> InspectAsync(WriteDbContext context, HashSet<string> businessMigrations, CancellationToken cancellationToken)
    {
        var applied = await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
        var messagingApplied = false;
        foreach (var id in applied)
        {
            if (string.Equals(id, migrationId, StringComparison.Ordinal))
            {
                messagingApplied = true;
            }
            else if (!businessMigrations.Contains(id))
            {
                throw new InvalidOperationException($"EF migration '{id}' is not owned by service '{service}'.");
            }
        }

        var command = context.Database.GetDbConnection().CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        Bind(command, "schema", schema);
        return await WolverinePostgresCatalog.ValidateAsync(command, schema, Marker, messagingApplied, cancellationToken).ConfigureAwait(false);
    }

    private async Task ExpandAsync(DbConnection connection, string historySchema, bool fresh, CancellationToken cancellationToken)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionLifetime = transaction.ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        command.Transaction = transaction;
        command.CommandText = "SELECT set_config('teck.messaging_schema', @schema, true), set_config('teck.messaging_binding', @binding, true), " +
            "set_config('teck.history_schema', @history_schema, true), set_config('teck.history_id', @id, true), set_config('teck.history_version', @version, true)";
        Bind(command, "schema", schema);
        Bind(command, "binding", Marker);
        Bind(command, "history_schema", historySchema);
        Bind(command, "id", migrationId);
        Bind(command, "version", ProductInfo.GetVersion());
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        command.Parameters.Clear();
        ConfigureMigration(command, fresh);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        command.CommandText = InsertHistory;
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
