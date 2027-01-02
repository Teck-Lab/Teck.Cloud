using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Scalar.AspNetCore;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Registers the configured Commerce gateway API catalogue.</summary>
public static class ApiCatalogueExtensions
{
    /// <summary>Adds the gateway catalogue only when <c lang="text">Commerce:ApiCatalog:Enabled</c> is true.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="configuration">Host configuration.</param>
    /// <param name="environment">Host environment.</param>
    /// <param name="admin">Whether this is the internal staff gateway.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="InvalidOperationException">The catalogue settings are unsafe or incomplete.</exception>
    public static IServiceCollection AddCommerceApiCatalogue(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment,
        bool admin = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var options = ApiCatalogueOptions.Load(configuration, environment);
        if (!options.Enabled || (!admin && options.ListenUrl is not null))
        {
            return services;
        }

        services.TryAddSingleton(TimeProvider.System);
        _ = services.AddSingleton<ApiCatalogueOptionsProvider>();
        _ = services.AddSingleton<ApiCatalogueStore>();
        _ = services.AddSingleton<ApiCatalogueEndpointRuntime>();
        if (options.ListenUrl is null)
        {
            _ = services.AddSingleton(provider => new GatewayCatalogue(admin, provider.GetRequiredService<CommerceAuthOptions>()));
            _ = services.AddSingleton<ApiCatalogueDiscovery>();
            _ = services.AddSingleton<ApiCatalogueEndpointGuard>();
            return services;
        }

        _ = services.AddSingleton<ApiCatalogueListener>();
        _ = services.AddHostedService(static provider => provider.GetRequiredService<ApiCatalogueListener>());
        return services;
    }

    /// <summary>Maps the route-filtered documentation on the gateway when enabled.</summary>
    /// <param name="app">The gateway application.</param>
    public static void MapCommerceApiCatalogue(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (app.Services.GetService<GatewayCatalogue>() is not { } catalogue)
        {
            return;
        }

        var settings = app.Services.GetRequiredService<ApiCatalogueOptionsProvider>();
        var discovery = app.Services.GetRequiredService<ApiCatalogueDiscovery>();
        _ = app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (path.StartsWithSegments(ApiCatalogueContracts.ScalarPath, StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/openapi", StringComparison.OrdinalIgnoreCase))
            {
                if (!settings.Current.Enabled || settings.Current.ListenUrl is not null
                    || (catalogue.Admin && (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                await discovery.RefreshAsync(context.RequestAborted).ConfigureAwait(false);
                if (settings.Current.Documents.Count == 0)
                {
                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }
            }

            await next(context).ConfigureAwait(false);
        });
        _ = app.MapScalarApiReference(ApiCatalogueContracts.ScalarPath, options => catalogue.Configure(options, settings.Current.Documents));
    }
}
