using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Persistence.Database;
using Shouldly;
using Teck.Cloud.SampleDomain.SampleService.Application;
using Teck.Cloud.SampleDomain.SampleService.Application.Items;
using Teck.Cloud.SampleDomain.SampleService.Infrastructure;
using Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database;
using Teck.Cloud.SampleDomain.SampleService.Infrastructure.Items;
using Xunit;

namespace SampleService.IntegrationTests;

/// <summary>Checks service registrations using the PostgreSQL provider without opening a connection.</summary>
public sealed class PersistenceTests
{
    /// <summary>Only the read context may use the replica.</summary>
    /// <param name="replica">Optional read connection.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("Host=replica.invalid")]
    public void ReadConnectionFallsBackToPrimary(string? replica)
    {
        const string Primary = "Host=primary.invalid";
        var services = new ServiceCollection();
        _ = services.AddPersistenceFoundation();
        _ = services.AddSampleServiceApplication();
        _ = services.AddSampleServiceInfrastructure(Primary, replica);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        _ = scope.ServiceProvider.GetRequiredService<SampleServiceItemPolicy>();
        var store = scope.ServiceProvider.GetRequiredService<SampleServiceItemStore>();
        store.ShouldBeSameAs(scope.ServiceProvider.GetRequiredService<SampleServiceItemStore>());
        var read = scope.ServiceProvider.GetRequiredService<SampleServiceReadDbContext>();
        read.Database.GetConnectionString().ShouldBe(replica ?? Primary);
        read.ChangeTracker.QueryTrackingBehavior.ShouldBe(QueryTrackingBehavior.NoTracking);
        var write = scope.ServiceProvider.GetRequiredService<DbContextOptions<SampleServiceWriteDbContext>>();
        write.Extensions.OfType<Microsoft.EntityFrameworkCore.Infrastructure.RelationalOptionsExtension>()
            .Single().ConnectionString.ShouldBe(Primary);
    }
}
