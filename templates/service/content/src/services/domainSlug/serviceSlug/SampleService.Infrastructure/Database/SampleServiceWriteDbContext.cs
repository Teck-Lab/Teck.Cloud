using Microsoft.EntityFrameworkCore;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Persistence.Database;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database;

/// <summary>Tracked aggregates, migrations and transactional outbox.</summary>
/// <param name="options">Provider and model configuration.</param>
/// <param name="operation">The established operation scope.</param>
/// <param name="outbox">Scoped transactional outbox.</param>
/// <param name="messaging">Current message context.</param>
public sealed class SampleServiceWriteDbContext(
    DbContextOptions<SampleServiceWriteDbContext> options,
    OperationContext operation,
    IDbContextOutbox outbox,
    IMessageContext messaging)
    : WriteDbContext(options, operation, outbox, messaging)
{
    /// <inheritdoc/>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        _ = modelBuilder.ApplyConfigurationsFromAssembly(typeof(SampleServiceWriteDbContext).Assembly, ModelConfigurationFilters.WriteConfigurationsFilter);
        base.OnModelCreating(modelBuilder);
    }
}
