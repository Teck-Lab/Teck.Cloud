using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Xunit;

namespace Commerce.ArchitectureTests;

/// <summary>Compare new migration sources with the pinned provider's own C# generator.</summary>
public sealed class MigrationSourceTests
{
    /// <summary>EF must load only tracked migration pairs. Reproduce new pairs from the model.</summary>
    [Fact]
    public void MigrationChangesMatchEfOutput()
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "Teck.Cloud.slnx")))
        {
            repository = repository.Parent;
        }

        Assert.NotNull(repository);
        var root = repository.FullName;
        var changes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Environment.GetEnvironmentVariable("TECK_MIGRATION_DIFF") is { } manifest)
        {
            foreach (var line in File.ReadLines(manifest))
            {
                var parts = line.Split('\t');
                changes.Add(parts[1], parts[0]);
            }

            Assert.NotEmpty(changes);
        }

        using var orders = new OrdersWriteDbContextFactory().CreateDbContext([]);
        using var licensing = new LicensingWriteDbContextFactory().CreateDbContext([]);
        Verify(orders, root, "src/services/commerce/orders/Orders.Infrastructure/Database/Migrations/", changes);
        Verify(licensing, root, "src/services/commerce/licensing/Licensing.Infrastructure/Database/Migrations/", changes);
        Assert.True(changes.Count == 0, $"Unexpected migration changes. Preserve history and scaffold from a registered write model: {string.Join(", ", changes.Keys)}");
    }

    private static void Verify(DbContext context, string root, string directory, Dictionary<string, string> changes)
    {
        var assembly = context.GetService<IMigrationsAssembly>();
        var entries = assembly.Migrations.ToArray();

        // EF can load classes outside the directory watched by the CI diff.
        var snapshot = assembly.ModelSnapshot!.GetType();
        var expectedFiles = entries.SelectMany(entry => new[] { entry.Key + ".cs", entry.Key + ".Designer.cs" })
            .Append(snapshot.Name + ".cs");
        var sources = Directory.EnumerateFiles(Path.Combine(root, directory), "*.cs").Select(Path.GetFileName);
        Assert.Equal(expectedFiles.Order(StringComparer.Ordinal), sources.Order(StringComparer.Ordinal));

        var first = Array.FindIndex(entries, entry => changes.ContainsKey(directory + entry.Key + ".cs"));
        if (first < 0)
        {
            return;
        }

        using var services = DesignServices(context);
        var generator = services.GetRequiredService<IMigrationsCodeGeneratorSelector>().Select("C#");
        var differ = context.GetService<IMigrationsModelDiffer>();
        var model = context.GetService<IDesignTimeModel>().Model;
        var previous = first == 0 ? null : Target(first - 1).GetRelationalModel();
        for (var index = first; index < entries.Length; index++)
        {
            var (id, type) = entries[index];
            var target = index == entries.Length - 1 ? model : Target(index);
            var current = target.GetRelationalModel();
            var up = differ.GetDifferences(previous, current);
            var down = differ.GetDifferences(current, previous);
            var migration = assembly.CreateMigration(type, context.Database.ProviderName!);
            Assert.DoesNotContain(migration.UpOperations, operation => operation is SqlOperation);
            Assert.DoesNotContain(migration.DownOperations, operation => operation is SqlOperation);
            var name = "_" + id;
            Check(id + ".cs", "A", generator.GenerateMigration(type.Namespace, name, up, down));
            Check(id + ".Designer.cs", "A", generator.GenerateMetadata(type.Namespace, context.GetType(), name, id, target));
            previous = current;
        }

        Check(
            snapshot.Name + ".cs",
            first == 0 ? "A" : "M",
            generator.GenerateSnapshot(snapshot.Namespace, context.GetType(), snapshot.Name, model, entries[^1].Key));

        IModel Target(int index)
        {
            var migration = assembly.CreateMigration(entries[index].Value, context.Database.ProviderName!);
            return context.GetService<IModelRuntimeInitializer>().Initialize(migration.TargetModel, designTime: true);
        }

        void Check(string file, string status, string expected)
        {
            var path = directory + file;
            Assert.True(
                changes.Remove(path, out var actual) && string.Equals(actual, status, StringComparison.Ordinal),
                $"Preserve existing migrations. Expected {status} for {path}.");
            var source = File.ReadAllText(Path.Combine(root, path));
            Assert.True(
                string.Equals(expected.ReplaceLineEndings(), source.ReplaceLineEndings(), StringComparison.Ordinal),
                $"Regenerate {path} with dotnet ef. Hand edits and custom SQL are forbidden.");
        }
    }

    private static ServiceProvider DesignServices(DbContext context)
    {
        var services = new ServiceCollection();
        _ = services.AddDbContextDesignTimeServices(context);
        var provider = Assembly.Load(context.Database.ProviderName!);
        var attribute = provider.GetCustomAttribute<DesignTimeProviderServicesAttribute>()!;
        var implementation = (IDesignTimeServices)Activator.CreateInstance(provider.GetType(attribute.TypeName, throwOnError: true)!)!;
        implementation.ConfigureDesignTimeServices(services);
        _ = services.AddEntityFrameworkDesignTimeServices();
        return services.BuildServiceProvider();
    }
}
