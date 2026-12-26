using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Persistence.Database;
using Teck.Cloud.SampleDomain.SampleService.Application.Items.ReadModels;
using Teck.Cloud.SampleDomain.SampleService.Domain.Aggregates.SampleServiceItems;
using Wolverine.EntityFrameworkCore;

namespace Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database;

/// <summary>SampleService persistence composition.</summary>
public static class PersistenceExtensions
{
    /// <summary>PostgreSQL schema for durable messages.</summary>
    public const string MessagingSchema = "serviceSlug_messages";

    /// <summary>Registers independent read and write contexts.</summary>
    /// <param name="services">Host services.</param>
    /// <param name="write">The writable database.</param>
    /// <param name="read">The optional replica.</param>
    public static void AddSampleServicePersistence(this IServiceCollection services, string write, string? read)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(write);
        _ = services.AddDbContext<SampleServiceReadDbContext>(options => options.UseNpgsql(read ?? write));
        _ = services.AddDbContextWithWolverineIntegration<SampleServiceWriteDbContext>(
            options => options.UseNpgsql(write), MessagingSchema);
        _ = services.AddWriteRepository<SampleServiceItem, Guid, SampleServiceWriteDbContext>();
        _ = services.AddReadRepository<SampleServiceItemReadModel, Guid, SampleServiceReadDbContext>();
        _ = services.AddEfUnitOfWork<SampleServiceWriteDbContext>();
    }
}
