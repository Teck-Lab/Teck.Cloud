using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using SharedKernel.Core.MultiTenancy;

namespace Teck.Cloud.Commerce.Orders.Infrastructure.Database;

/// <summary>Builds only the write model for EF tooling, without a database or running message bus.</summary>
public sealed class OrdersWriteDbContextFactory : IDesignTimeDbContextFactory<OrdersWriteDbContext>
{
    /// <inheritdoc/>
    public OrdersWriteDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<OrdersWriteDbContext>().UseNpgsql().Options;
        var operation = new OperationContext();
        operation.Initialize(DataScope.Global);

        // Scaffolding never saves application changes or dispatches messages.
        return new OrdersWriteDbContext(options, operation, outbox: null!, messaging: null!);
    }
}
