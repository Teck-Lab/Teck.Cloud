using Microsoft.EntityFrameworkCore;
using Npgsql;
using SharedKernel.Persistence.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database.Migrations;

namespace Teck.Cloud.Commerce.Orders.Host;

internal static class OrdersMigrationRunner
{
    internal static string ResolveSchema(IConfiguration configuration)
    {
        var name = configuration["CommerceOrders:MessagingSchema"] ?? "orders_messaging";
        return name.Length is 0 or > 63 || char.IsAsciiDigit(name[0]) || name.StartsWith("pg_", StringComparison.Ordinal)
            || name.Any(static c => c != '_' && !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c))
            ? throw new InvalidOperationException("CommerceOrders:MessagingSchema must be a lowercase PostgreSQL identifier.")
            : name;
    }

    internal static Task RunAsync(string[] args) =>
        PostgresMessagingMigration.RunAsync<OrdersWriteDbContext>(
            args,
            "orders",
            static configuration => new AddOrdersMessagingCompatibility(ResolveSchema(configuration)),
            static (options, connection) => options.UseNpgsql(
                new NpgsqlConnectionStringBuilder(connection) { Pooling = false }.ConnectionString,
                provider => provider.MigrationsAssembly(typeof(OrdersWriteDbContext).Assembly)),
            CancellationToken.None);
}
