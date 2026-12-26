using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Infrastructure.Hosting;
using Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

namespace Teck.Cloud.Commerce.Gateway.Http;

/// <summary>Registers the gateway host endpoints together so FastEndpoints initializes once.</summary>
public static class CommerceEdgeHealth
{
    /// <summary>Registers probes and the optional gateway document endpoint.</summary>
    /// <param name="services">Gateway services.</param>
    public static void AddCommerceEdgeHealth(this IServiceCollection services)
    {
        List<Type>[] endpoints = [[typeof(EdgeHealthEndpoint)]];
        if (services.Any(descriptor => descriptor.ServiceType == typeof(GatewayCatalogue)))
        {
            endpoints[0].Add(typeof(GetCatalogueDocumentEndpoint));
        }

        _ = services.AddFastEndpoints(endpoints);
    }

    /// <summary>Maps the registered gateway endpoints.</summary>
    /// <param name="app">The public gateway application.</param>
    /// <returns>The application.</returns>
    public static WebApplication MapCommerceEdgeHealth(this WebApplication app)
    {
        app.UseServiceApi();
        return app;
    }
}
