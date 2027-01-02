using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using ServiceScan.SourceGenerator;
using SharedKernel.Persistence.Database;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Application.Orders.ReadModels;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Baskets;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Idempotency;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.OrderAudit;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Orders;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.PlacementProbe;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.ProviderEvent;
using Teck.Cloud.Commerce.Orders.Domain.Aggregates.Reconciliation;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Security;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;

namespace Teck.Cloud.Commerce.Orders.Infrastructure;

/// <summary>Generated persistence and worker-store registrations with explicit context and factory wiring.</summary>
public static partial class DependencyInjection
{
    /// <summary>Registers the distinct read/write contexts, repositories, ports and worker stores.</summary>
    /// <remarks>Connection-specific contexts, the data source, repositories with an explicitly chosen
    /// context, and primary-entitlement read/write repositories remain explicit here; conventional
    /// ports and stores come from the generated registrations below.</remarks>
    /// <param name="services">Host registrations.</param>
    /// <param name="configuration">Host configuration.</param>
    /// <returns>The configured registrations.</returns>
    /// <exception cref="InvalidOperationException">The Orders connection string is not configured.</exception>
    public static IServiceCollection AddOrdersInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var write = configuration.GetConnectionString("orders")
            ?? throw new InvalidOperationException("ConnectionStrings:orders is required.");
        var read = configuration.GetConnectionString("orders-read") ?? write;
        _ = services.AddDbContext<OrdersWriteDbContext>(options => options.UseNpgsql(
            write,
            npgsql => npgsql.MigrationsAssembly(typeof(OrdersWriteDbContext).Assembly.GetName().Name)));
        _ = services.AddDbContext<OrdersReadDbContext>(options => options.UseNpgsql(read));
        _ = services.AddSingleton(new NpgsqlDataSourceBuilder(write).Build());

        // Entitlement decisions must read the authoritative primary row; the orders-read
        // projection is a replica and may lag behind the committed generation.
        _ = services.AddReadRepository<Order, Guid, OrdersWriteDbContext>();
        _ = services.AddWriteRepository<Order, Guid, OrdersWriteDbContext>();
        _ = services.AddRepositories<Basket, Guid, OrdersReadDbContext, OrdersWriteDbContext>();
        _ = services.AddRepositories<OrderAuditEntry, Guid, OrdersReadDbContext, OrdersWriteDbContext>();
        _ = services.AddRepositories<IdempotencyReceipt, Guid, OrdersReadDbContext, OrdersWriteDbContext>();
        _ = services.AddRepositories<PlacementProbeWork, Guid, OrdersReadDbContext, OrdersWriteDbContext>();
        _ = services.AddRepositories<ProviderEventReceipt, Guid, OrdersReadDbContext, OrdersWriteDbContext>();
        _ = services.AddRepositories<ReconciliationJob, Guid, OrdersReadDbContext, OrdersWriteDbContext>();
        _ = services.AddReadRepository<OrderReadModel, Guid, OrdersReadDbContext>();
        _ = services.AddReadRepository<OrderAuditReadModel, Guid, OrdersReadDbContext>();
        _ = services.AddReadRepository<BasketReadModel, Guid, OrdersReadDbContext>();
        return services.AddGeneratedOrdersInfrastructureServices();
    }

    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(HmacStaffDiscoveryCursorCodec),
        AssignableTo = typeof(IStaffDiscoveryCursorCodec),
        Lifetime = ServiceLifetime.Singleton,
        AsImplementedInterfaces = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(KeycloakStaffOrganizationDirectory),
        AssignableTo = typeof(IStaffOrganizationDirectory),
        Lifetime = ServiceLifetime.Scoped,
        AsImplementedInterfaces = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(HmacOrderCursorCodec),
        AssignableTo = typeof(IOrderCursorCodec),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Infrastructure.HmacOrderCursorCodec",
        Lifetime = ServiceLifetime.Singleton,
        AsImplementedInterfaces = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(AdvisoryCheckoutIntentLock),
        AssignableTo = typeof(ICheckoutIntentLock),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Infrastructure.AdvisoryCheckoutIntentLock",
        Lifetime = ServiceLifetime.Scoped,
        AsImplementedInterfaces = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(ProbeWorkStore),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Infrastructure.Work.ProbeWorkStore",
        Lifetime = ServiceLifetime.Scoped,
        AsSelf = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(ReconciliationJobStore),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Infrastructure.Work.ReconciliationJobStore",
        Lifetime = ServiceLifetime.Scoped,
        AsSelf = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(OrderWorkStore),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Infrastructure.Work.OrderWorkStore",
        Lifetime = ServiceLifetime.Scoped,
        AsSelf = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(ExpiredEntitlementStore),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Infrastructure.Work.ExpiredEntitlementStore",
        Lifetime = ServiceLifetime.Scoped,
        AsSelf = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(ProviderReceiptStore),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Infrastructure.Work.ProviderReceiptStore",
        Lifetime = ServiceLifetime.Scoped,
        AsSelf = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(StripeWebhookIntake),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Infrastructure.Work.StripeWebhookIntake",
        Lifetime = ServiceLifetime.Scoped,
        AsSelf = true)]
    private static partial IServiceCollection AddGeneratedOrdersInfrastructureServices(this IServiceCollection services);
}
