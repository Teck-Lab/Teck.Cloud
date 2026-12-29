using SharedKernel.Infrastructure.Hosting;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Composition;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Http;
using Teck.Cloud.Commerce.Gateway.Proxy;
using Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

namespace Teck.Cloud.Commerce.AdminGateway.Host;

/// <summary>Composes the standalone staff commerce edge process.</summary>
public static class AdminGatewayHost
{
    /// <summary>Builds the staff edge with standard configuration and no fixture identity path.</summary>
    /// <param name="args">Host arguments.</param>
    /// <returns>The unstarted application.</returns>
    public static WebApplication Build(string[] args) => Build(args, configure: null);

    /// <summary>Builds the staff edge with an optional composition test hook.</summary>
    /// <param name="args">Host arguments.</param>
    /// <param name="configure">Optional late service replacement for isolated tests; never registers fixtures here.</param>
    /// <returns>The unstarted application.</returns>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.AddFoundationHost();
        var authentication = CommerceAuth.FromConfiguration(builder.Configuration);
        var gateway = CommerceGatewayOptions.Load(builder.Configuration, builder.Environment);
        _ = builder.Services.AddCommerceAdminGatewayAuth(authentication, builder.Environment.EnvironmentName);
        _ = builder.Services.AddAdminCommerceEdge(gateway);
        _ = builder.Services.AddCommerceApiCatalogue(builder.Configuration, builder.Environment);
        configure?.Invoke(builder);

        builder.Services.AddCommerceEdgeHealth();
        var app = builder.Build();
        _ = app.UseRouting();
        _ = app.UseCommerceProblemStatusPages();
        _ = app.UseAuthentication();
        _ = app.UseAuthorization();
        _ = app.Use(ValidateAdminIdentifierPathsAsync);
        app.MapCommerceApiCatalogue();
        _ = app.UseCommerceEdgeProxy();
        _ = app.MapReverseProxy();
        _ = app.MapCommerceEdgeHealth();
        return app;
    }

    private static async Task ValidateAdminIdentifierPathsAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var invalidTenant =
            context.Request.Path.StartsWithSegments("/v1/admin/commerce/tenants", StringComparison.Ordinal)
            && context.Request.RouteValues.TryGetValue("tenantId", out var tenantValue)
            && !CommerceRequestValidation.TryUuid(tenantValue as string, out _);
        var invalidOrder =
            context.Request.Path.StartsWithSegments("/v1/admin/commerce/order-lookup", StringComparison.Ordinal)
            && context.Request.RouteValues.TryGetValue("orderId", out var orderValue)
            && !CommerceRequestValidation.TryUuid(orderValue as string, out _);
        if (invalidTenant || invalidOrder)
        {
            await CommerceHttpResults.WriteProblemAsync(context, CommerceProblemFactory.FromCode(CommerceErrorCodes.InvalidRequest))
                .ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }
}
