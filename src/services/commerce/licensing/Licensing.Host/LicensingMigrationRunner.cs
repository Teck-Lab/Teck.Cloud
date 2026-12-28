using Microsoft.EntityFrameworkCore;
using SharedKernel.Infrastructure.Messaging;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;

namespace Teck.Cloud.Commerce.Licensing.Host;

internal static class LicensingMigrationRunner
{
    internal const string MessagingSchema = "licensing_messages";

    internal static Task RunAsync(string[] args, CancellationToken cancellationToken) =>
        ServiceDatabaseMigration.RunAsync<LicensingWriteDbContext>(
            args,
            "LicensingWrite",
            "licensing",
            "20261217000000_AddLicensingMessagingCompatibility",
            static _ => MessagingSchema,
            static (options, connection, historySchema) => options.UseNpgsql(connection, contextOwnsConnection: false, provider => provider
                .MigrationsAssembly(typeof(LicensingWriteDbContext).Assembly)
                .MigrationsHistoryTable("__EFMigrationsHistory", historySchema)),
            cancellationToken);
}
