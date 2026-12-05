using System.Net.Http.Headers;
using SharedKernel.Infrastructure.Auth;
using SharedKernel.Infrastructure.Hosting;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Composition;
using Teck.Cloud.Commerce.Gateway.Http;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;

namespace Teck.Cloud.Commerce.CustomerGateway.Host;

/// <summary>Composes the standalone customer commerce edge process.</summary>
public static class CustomerGatewayHost
{
    /// <summary>Builds the customer edge with standard configuration and no fixture identity path.</summary>
    /// <param name="args">Host arguments.</param>
    /// <returns>The unstarted application.</returns>
    public static WebApplication Build(string[] args) => Build(args, configure: null);

    /// <summary>Builds the customer edge with an optional composition test hook.</summary>
    /// <param name="args">Host arguments.</param>
    /// <param name="configure">Optional late service replacement for isolated tests; never registers fixtures here.</param>
    /// <returns>The unstarted application.</returns>
    /// <exception cref="InvalidOperationException">The YARP Orders HTTP destination is missing.</exception>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.AddFoundationHost();
        var authentication = CommerceAuth.FromConfiguration(builder.Configuration);
        var directory = CommerceDirectoryOptions.Load(builder.Configuration);
        var gateway = CommerceGatewayOptions.Load(builder.Configuration, requireLicensing: true);
        _ = builder.Services.AddCommerceGatewayDirectory(directory, authentication);
        _ = builder.Services.AddCommerceCustomerGatewayAuth(authentication);
        _ = builder.Services.AddCustomerCommerceGateway(gateway);
        AddCommerceYarp(builder.Services, gateway);
        _ = builder.Services.AddFoundationApi(global::CustomerGateway.Host.DiscoveredTypes.All);
        configure?.Invoke(builder);

        var app = builder.Build();
        _ = app.UseRouting();
        _ = app.UseCommerceProblemStatusPages();
        _ = app.UseAuthentication();
        _ = app.UseAuthorization();
        if (gateway.OrdersHttpAddress is not null)
        {
            _ = app.MapReverseProxy();
        }

        app.UseFoundationApi(exposeDocumentation: builder.Configuration.GetValue("Commerce:ExposeDocumentation", defaultValue: false));
        _ = app.MapCommerceEdgeHealth();
        return app;
    }

    private static void AddCommerceYarp(IServiceCollection services, CommerceGatewayOptions gateway)
    {
        if (gateway.OrdersHttpAddress is not { } ordersHttp)
        {
            // The gateway matrix uses the gRPC compatibility adapter only; production always supplies the HTTP edge.
            return;
        }

        _ = services.AddReverseProxy()
            .LoadFromMemory(
                [
                    Route("getCommerceCatalog", "/v1/commerce/catalog", []),
                    Route("getCommerceBasket", "/v1/commerce/basket", ["GET"]),
                    Route("putCommerceBasket", "/v1/commerce/basket", ["PUT"]),
                ],
                [
                    new ClusterConfig
                    {
                        ClusterId = "orders-v1",
                        Destinations = new Dictionary<string, DestinationConfig>(StringComparer.Ordinal)
                        {
                            ["orders"] = new() { Address = ordersHttp.AbsoluteUri },
                        },
                    },
                ])
            .AddTransforms(context => context.AddRequestTransform(async transform =>
            {
                var tokens = transform.HttpContext.RequestServices.GetRequiredService<IAccessTokenProvider>();
                var token = await tokens.GetTokenAsync(CommerceAuth.OrdersAudience, transform.HttpContext.RequestAborted)
                    .ConfigureAwait(false);
                transform.ProxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }));
    }

    private static RouteConfig Route(string id, string path, string[] methods) => new()
    {
        RouteId = id,
        ClusterId = "orders-v1",
        Match = new RouteMatch { Path = path, Methods = methods },
        AuthorizationPolicy = CommerceAuth.CustomerPolicy,
    };
}
