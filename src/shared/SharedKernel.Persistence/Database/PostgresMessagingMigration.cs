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
    private const string Acquire = "SET lock_timeout = '30000ms'; SET search_path = public; SELECT pg_advisory_lock(" + LockKey + ");";
    private const string Release = "SELECT pg_advisory_unlock(" + LockKey + ");";
    private const string InsertHistory = "INSERT INTO public.\"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES (@id, @version)";

    private string Marker => $"teck.cloud.messaging-schema:{service}:{migrationId}:{schema}";

    private string Schema => schema;

    /// <summary>Applies business migrations and a versioned messaging expansion without starting a runtime.</summary>
    /// <typeparam name="TWrite">Service write context.</typeparam>
    /// <param name="args">CLI settings, including the migration switch.</param>
    /// <param name="connectionName">Named primary connection.</param>
    /// <param name="selectMigration">Resolves the service migration from trusted settings.</param>
    /// <param name="configure">Registers the provider for a dedicated, non-pooling session without retries.</param>
    /// <param name="cancellationToken">Migration cancellation.</param>
    /// <returns>The migration task.</returns>
    /// <exception cref="InvalidOperationException">The write connection is not configured.</exception>
    public static Task RunAsync<TWrite>(
        string[] args,
        string connectionName,
        Func<IConfiguration, PostgresMessagingMigration> selectMigration,
        Action<DbContextOptionsBuilder, string> configure,
        CancellationToken cancellationToken)
        where TWrite : WriteDbContext
    {
        ArgumentNullException.ThrowIfNull(selectMigration);
        ArgumentNullException.ThrowIfNull(configure);
        return RunCoreAsync<TWrite>(args, connectionName, selectMigration, configure, cancellationToken);
    }

    /// <summary>Sets the service-owned DDL, with the target and binding supplied as SQL parameters.</summary>
    /// <param name="command">The migration transaction command.</param>
    /// <param name="fresh">Whether the schema is absent.</param>
    protected abstract void ConfigureMigration(DbCommand command, bool fresh);

    private static async Task RunCoreAsync<TWrite>(
        string[] args,
        string connectionName,
        Func<IConfiguration, PostgresMessagingMigration> selectMigration,
        Action<DbContextOptionsBuilder, string> configure,
        CancellationToken cancellationToken)
        where TWrite : WriteDbContext
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        _ = builder.Configuration.AddEnvironmentVariables().AddCommandLine([.. args.Where(static arg => !string.Equals(arg, "--migrate", StringComparison.Ordinal))]);
        var connection = builder.Configuration.GetConnectionString(connectionName)
            ?? throw new InvalidOperationException($"ConnectionStrings:{connectionName} is required.");
        var migration = selectMigration(builder.Configuration);
        _ = builder.Services.AddPersistenceFoundation();
        _ = builder.Services.AddDbContextWithWolverineIntegration<TWrite>(options => configure(options, connection), migration.Schema);
        _ = builder.Services.AddWolverine(ExtensionDiscovery.ManualOnly, options =>
        {
            _ = options.Discovery.DisableConventionalDiscovery();
            options.AutoBuildMessageStorageOnStartup = JasperFx.AutoCreate.None;
        });
        using var host = builder.Build();
        var scope = host.Services.CreateAsyncScope();
        await using var lifetime = scope.ConfigureAwait(false);
        scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
        var context = scope.ServiceProvider.GetRequiredService<TWrite>();
        await migration.ApplyAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private static void Bind(DbCommand command, string name, string value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        _ = command.Parameters.Add(parameter);
    }

    private async Task ApplyAsync(WriteDbContext context, CancellationToken cancellationToken)
    {
        await context.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var connection = context.Database.GetDbConnection();
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        command.CommandTimeout = 35;
        command.CommandText = Acquire;
        Bind(command, "owner", service);
        try
        {
            _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            var before = await InspectAsync(context, cancellationToken).ConfigureAwait(false);
            if ((await context.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any())
            {
                await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            }

            if (connection.State != ConnectionState.Open)
            {
                throw new InvalidOperationException("The migration lost its PostgreSQL session.");
            }

            if (before != WolverinePostgresCatalog.State.Current)
            {
                await ExpandAsync(connection, before == WolverinePostgresCatalog.State.Absent, cancellationToken).ConfigureAwait(false);
            }

            if (await InspectAsync(context, cancellationToken).ConfigureAwait(false) != WolverinePostgresCatalog.State.Current)
            {
                throw new InvalidOperationException("The messaging migration was not recorded.");
            }
        }
        finally
        {
            // Physical close also releases the lock if acquisition or unlock was interrupted.
            if (connection.State == ConnectionState.Open)
            {
                command.CommandText = Release;
                _ = await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await context.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    private async Task<WolverinePostgresCatalog.State> InspectAsync(WriteDbContext context, CancellationToken cancellationToken)
    {
        var applied = await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
        var command = context.Database.GetDbConnection().CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        Bind(command, "schema", schema);
        Bind(command, "prefix", $"teck.cloud.messaging-schema:{service}:");
        return await WolverinePostgresCatalog.ValidateAsync(command, schema, Marker, applied.Contains(migrationId, StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
    }

    private async Task ExpandAsync(DbConnection connection, bool fresh, CancellationToken cancellationToken)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var transactionLifetime = transaction.ConfigureAwait(false);
        var command = connection.CreateCommand();
        await using var lifetime = command.ConfigureAwait(false);
        command.Transaction = transaction;
        command.CommandText = "SELECT set_config('teck.messaging_schema', @schema, true), set_config('teck.messaging_binding', @binding, true)";
        Bind(command, "schema", schema);
        Bind(command, "binding", Marker);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        command.Parameters.Clear();
        ConfigureMigration(command, fresh);
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        command.CommandText = InsertHistory;
        Bind(command, "id", migrationId);
        Bind(command, "version", ProductInfo.GetVersion());
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
