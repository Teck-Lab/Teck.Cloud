using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Xunit;

namespace Commerce.ArchitectureTests;

/// <summary>Checks the actual EF design-time models offline in affected CI.</summary>
public sealed class MigrationTests
{
    /// <summary>Orders migrations follow the tracked write model.</summary>
    [Fact]
    public void OrdersWriteModelIsMigrated()
    {
        using var context = new OrdersWriteDbContextFactory().CreateDbContext([]);
        AssertMigrations(context);
    }

    /// <summary>Licensing migrations follow the tracked write model.</summary>
    [Fact]
    public void LicensingWriteModelIsMigrated()
    {
        using var context = new LicensingWriteDbContextFactory().CreateDbContext([]);
        AssertMigrations(context);
    }

    private static void AssertMigrations(DbContext context)
    {
        var assembly = context.GetService<IMigrationsAssembly>();
        Assert.NotEmpty(assembly.Migrations);
        Assert.NotNull(assembly.ModelSnapshot);
        Assert.Equal(assembly.Migrations.Keys.Last(), assembly.ModelSnapshot.LastMigrationId);
        Assert.False(
            context.Database.HasPendingModelChanges(),
            $"Scaffold the missing {context.GetType().Name} migration. See docs/development/database-migrations.md.");

        // A hand-written Migration with no generated designer has an empty target model.
        foreach (var migration in assembly.Migrations.Values)
        {
            var instance = assembly.CreateMigration(migration, context.Database.ProviderName!);
            Assert.DoesNotContain(instance.UpOperations, operation => operation is SqlOperation);
            Assert.DoesNotContain(instance.DownOperations, operation => operation is SqlOperation);
            var target = instance.TargetModel;
            Assert.NotEmpty(target.GetEntityTypes());
            Assert.DoesNotContain(target.GetEntityTypes(), entity =>
                entity.GetTableName()?.StartsWith("wolverine_", StringComparison.OrdinalIgnoreCase) == true);
        }
    }
}
