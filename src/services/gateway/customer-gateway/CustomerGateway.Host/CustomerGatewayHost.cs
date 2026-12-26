using SharedKernel.Infrastructure.Hosting;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Composition;
using Teck.Cloud.Commerce.Gateway.Http;
using Teck.Cloud.Commerce.Gateway.Proxy;
using Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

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
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.AddFoundationHost();
        var authentication = CommerceAuth.FromConfiguration(builder.Configuration);
        var gateway = CommerceGatewayOptions.Load(builder.Configuration, builder.Environment);
        _ = builder.Services.AddCommerceCustomerGatewayAuth(authentication, builder.Environment.EnvironmentName);
        _ = builder.Services.AddCustomerCommerceEdge(gateway);
        _ = builder.Services.AddCommerceApiCatalogue(builder.Configuration, builder.Environment, admin: false);
        configure?.Invoke(builder);

        builder.Services.AddCommerceEdgeHealth();
        var app = builder.Build();
        _ = app.UseRouting();
        _ = app.UseCommerceProblemStatusPages();
        _ = app.UseAuthentication();
        _ = app.UseAuthorization();
        app.MapCommerceApiCatalogue();
        _ = app.UseCommerceEdgeProxy();
        _ = app.MapReverseProxy();
        _ = app.MapCommerceEdgeHealth();
        return app;
    }
}
