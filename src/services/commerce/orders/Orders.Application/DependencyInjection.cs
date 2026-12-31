using Microsoft.Extensions.DependencyInjection;
using ServiceScan.SourceGenerator;
using Teck.Cloud.Commerce.Orders.Application.Catalog;
using Teck.Cloud.Commerce.Orders.Application.Orders.Entitlements;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.GetAdminWorkspace.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ListAdminOrderWorkQueue.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.ResolveAdminOrder.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Features.SearchAdminOrganizations.V1;
using Teck.Cloud.Commerce.Orders.Application.Orders.Identity;

namespace Teck.Cloud.Commerce.Orders.Application;

/// <summary>Generated application-helper registrations; handlers are discovered by Wolverine.</summary>
public static partial class DependencyInjection
{
    /// <summary>Registers catalog policy and application helpers.</summary>
    /// <param name="services">Host registrations.</param>
    /// <returns>The configured registrations.</returns>
    public static IServiceCollection AddOrdersApplication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _ = services.AddScoped<SearchAdminOrganizationsService>();
        _ = services.AddScoped<GetAdminWorkspaceService>();
        _ = services.AddScoped<ResolveAdminOrderService>();
        _ = services.AddScoped<ListAdminOrderWorkQueueService>();
        return services.AddGeneratedOrdersApplicationServices();
    }

    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(CatalogService),
        AssignableTo = typeof(CatalogService),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Application.Catalog.CatalogService",
        Lifetime = ServiceLifetime.Singleton,
        AsSelf = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(OrderProductFamilyHistory),
        AssignableTo = typeof(OrderProductFamilyHistory),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Application.Orders.Identity.OrderProductFamilyHistory",
        Lifetime = ServiceLifetime.Singleton,
        AsSelf = true)]
    [GenerateServiceRegistrations(
        FromAssemblyOf = typeof(CommerceLicenseResolver),
        AssignableTo = typeof(CommerceLicenseResolver),
        TypeNameFilter = "Teck.Cloud.Commerce.Orders.Application.Orders.Entitlements.CommerceLicenseResolver",
        Lifetime = ServiceLifetime.Scoped,
        AsSelf = true)]
    private static partial IServiceCollection AddGeneratedOrdersApplicationServices(this IServiceCollection services);
}
