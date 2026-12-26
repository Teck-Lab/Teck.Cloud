using Microsoft.EntityFrameworkCore;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Persistence.Database;

namespace Teck.Cloud.SampleDomain.SampleService.Infrastructure.Database;

/// <summary>Untracked tenant projections.</summary>
/// <param name="options">Provider and model configuration.</param>
/// <param name="operation">The established operation scope.</param>
public sealed class SampleServiceReadDbContext(
    DbContextOptions<SampleServiceReadDbContext> options,
    OperationContext operation)
    : ScopedDbContext(options, operation, readOnly: true)
{
    /// <inheritdoc/>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        _ = modelBuilder.ApplyConfigurationsFromAssembly(typeof(SampleServiceReadDbContext).Assembly, ModelConfigurationFilters.ReadConfigurationsFilter);
        base.OnModelCreating(modelBuilder);
    }
}
