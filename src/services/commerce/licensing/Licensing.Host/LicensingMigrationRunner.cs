using Microsoft.EntityFrameworkCore;
using Npgsql;
using SharedKernel.Persistence.Database;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database.Migrations;

namespace Teck.Cloud.Commerce.Licensing.Host;

internal static class LicensingMigrationRunner
{
    internal const string MessagingSchema = "licensing_messages";

    internal static Task RunAsync(string[] args) =>
        PostgresMessagingMigration.RunAsync<LicensingWriteDbContext>(
            args,
            "LicensingWrite",
            static _ => new AddLicensingMessagingCompatibility(MessagingSchema),
            static (options, connection) => options.UseNpgsql(
                new NpgsqlConnectionStringBuilder(connection) { Pooling = false }.ConnectionString,
                provider => provider.MigrationsAssembly(typeof(LicensingWriteDbContext).Assembly)),
            CancellationToken.None);
}
