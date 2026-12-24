using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Infrastructure.Hosting;

namespace Teck.Cloud.Commerce.Gateway.Http;

/// <summary>Exposes only process probes on the public proxy hosts.</summary>
public static class CommerceEdgeHealth
{
    /// <summary>Registers only the health endpoint, keeping catalogue routes off the proxy listener.</summary>
    /// <param name="services">Gateway services.</param>
    public static void AddCommerceEdgeHealth(this IServiceCollection services)
    {
        List<Type>[] endpoints = [[typeof(EdgeHealthEndpoint)]];
        _ = services.AddFastEndpoints(endpoints);
    }

    /// <summary>Maps the three process probes.</summary>
    /// <param name="app">The public gateway application.</param>
    /// <returns>The application.</returns>
    public static WebApplication MapCommerceEdgeHealth(this WebApplication app)
    {
        app.UseServiceApi();
        return app;
    }
}
