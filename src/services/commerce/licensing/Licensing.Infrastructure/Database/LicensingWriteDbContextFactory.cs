using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using SharedKernel.Core.MultiTenancy;

namespace Teck.Cloud.Commerce.Licensing.Infrastructure.Database;

/// <summary>Builds only the write model for EF tooling, without a database or running message bus.</summary>
public sealed class LicensingWriteDbContextFactory : IDesignTimeDbContextFactory<LicensingWriteDbContext>
{
    /// <inheritdoc/>
    public LicensingWriteDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<LicensingWriteDbContext>().UseNpgsql().Options;
        var operation = new OperationContext();
        operation.Initialize(DataScope.Global);

        // Scaffolding never saves application changes or dispatches messages.
        return new LicensingWriteDbContext(options, operation, outbox: null!, messaging: null!);
    }
}
