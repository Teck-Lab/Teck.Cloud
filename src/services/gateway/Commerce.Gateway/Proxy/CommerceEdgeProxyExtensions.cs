using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Teck.Cloud.Commerce.Gateway.Composition;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Wires one public edge as a pure YARP proxy over the fixed Orders HTTP cluster.</summary>
public static class CommerceEdgeProxyExtensions
{
    private const string OrdersDestinationId = "orders";

    /// <summary>Registers the customer edge proxy and its organization-preserving token exchange.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Validated Orders HTTP origin and transport.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddCustomerCommerceEdge(this IServiceCollection services, CommerceGatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        _ = services.AddScoped<IOrdersHttpTokenExchange, CustomerOrdersHttpTokenExchange>();
        return AddCommerceEdgeProxy(services, options, CustomerCommerceRoutes.PublicRoutes);
    }

    /// <summary>Registers the admin edge proxy and its scope-free staff token exchange.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Validated Orders HTTP origin and transport.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddAdminCommerceEdge(this IServiceCollection services, CommerceGatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        _ = services.AddScoped<IOrdersHttpTokenExchange, AdminOrdersHttpTokenExchange>();
        return AddCommerceEdgeProxy(services, options, AdminCommerceRoutes.PublicRoutes);
    }

    /// <summary>Adds the exact route match, policy and destination without retries or extra proxy verbs.</summary>
    /// <param name="app">The edge pipeline.</param>
    /// <returns>The pipeline.</returns>
    public static IApplicationBuilder UseCommerceEdgeProxy(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(CommerceEdgeProxyMiddleware.InvokeAsync);
    }

    private static IServiceCollection AddCommerceEdgeProxy(
        IServiceCollection services,
        CommerceGatewayOptions options,
        IReadOnlyList<CommerceEdgeRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(routes);
        _ = services.AddSingleton(options);
        var proxy = services.AddReverseProxy().LoadFromMemory(RouteConfigs(routes), [OrdersCluster(options)]);
        _ = proxy.AddTransforms(transform =>
        {
            transform.UseDefaultForwarders = false;
            _ = transform.AddRequestTransform(CommerceEdgeProxyTransforms.ApplyRequestAsync);
            _ = transform.AddResponseTransform(CommerceEdgeProxyTransforms.ApplyResponseAsync);
        });
        return services;
    }

    private static RouteConfig[] RouteConfigs(IReadOnlyList<CommerceEdgeRoute> routes)
    {
        var configs = new RouteConfig[routes.Count];
        for (var index = 0; index < routes.Count; index++)
        {
            var route = routes[index];
            configs[index] = new RouteConfig
            {
                RouteId = route.RouteId,
                ClusterId = route.ClusterId,
                AuthorizationPolicy = route.AuthorizationPolicy,
                Match = new RouteMatch
                {
                    Path = route.Path,
                    Methods = [route.Method],
                },
            };
        }

        return configs;
    }

    private static ClusterConfig OrdersCluster(CommerceGatewayOptions options)
    {
        var destinations = new Dictionary<string, DestinationConfig>(StringComparer.Ordinal)
        {
            [OrdersDestinationId] = new DestinationConfig { Address = options.OrdersHttpAddress.AbsoluteUri },
        };
        return new ClusterConfig
        {
            ClusterId = CommerceEdgeRouteTable.OrdersClusterId,
            Destinations = destinations,
        };
    }
}
