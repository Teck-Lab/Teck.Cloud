using Microsoft.EntityFrameworkCore;
using Npgsql;
using SharedKernel.Persistence.Database;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database.Migrations;

namespace Teck.Cloud.Commerce.Licensing.Host;

internal static class LicensingMigrationRunner
{
    internal const string MessagingSchema = "licensing_messages";

    internal static Task RunAsync(string[] args, CancellationToken cancellationToken) =>
        PostgresMessagingMigration.RunAsync<LicensingWriteDbContext>(
            args,
            "LicensingWrite",
            static _ => new AddLicensingMessagingCompatibility(MessagingSchema),
            static connection => new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { Pooling = false }.ConnectionString),
            static (options, connection, historySchema) => options.UseNpgsql(connection, contextOwnsConnection: false, provider => provider
                .MigrationsAssembly(typeof(LicensingWriteDbContext).Assembly)
                .MigrationsHistoryTable("__EFMigrationsHistory", historySchema)),
            cancellationToken);
}
