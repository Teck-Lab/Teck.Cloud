using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using SharedKernel.Infrastructure.Messaging;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;

namespace Teck.Cloud.Commerce.Orders.Host;

internal static class OrdersMigrationRunner
{
    internal static string ResolveSchema(IConfiguration configuration)
    {
        var name = configuration["CommerceOrders:MessagingSchema"] ?? "orders_messaging";
        return name switch
        {
            "orders" => throw new InvalidOperationException("CommerceOrders:MessagingSchema cannot use the Orders business schema 'orders'."),
            "orders_authorization" => throw new InvalidOperationException("CommerceOrders:MessagingSchema cannot use the reserved Orders authorization schema 'orders_authorization'."),
            _ when name.Length is 0 or > 63 || char.IsAsciiDigit(name[0]) || name.StartsWith("pg_", StringComparison.Ordinal)
                || name.Any(static c => c != '_' && !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c))
                => throw new InvalidOperationException("CommerceOrders:MessagingSchema must be a lowercase PostgreSQL identifier."),
            _ => name,
        };
    }

    internal static Task RunAsync(string[] args, CancellationToken cancellationToken) =>
        ServiceDatabaseMigration.RunAsync<OrdersWriteDbContext>(
            args,
            "orders",
            "orders",
            ResolveSchema,
            static (options, connection, historySchema) => options.UseNpgsql(connection, contextOwnsConnection: false, provider => provider
                .MigrationsHistoryTable(HistoryRepository.DefaultTableName, historySchema)),
            cancellationToken);
}
