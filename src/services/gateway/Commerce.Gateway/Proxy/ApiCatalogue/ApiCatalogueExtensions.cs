using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Registers the isolated Commerce API catalogue used only by the Admin gateway.</summary>
public static class ApiCatalogueExtensions
{
    /// <summary>Adds the loopback catalogue listener only when <c lang="text">Commerce:ApiCatalog:Enabled</c> is true.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="configuration">Host configuration.</param>
    /// <param name="environment">Host environment; enabling is refused outside Development and Testing.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="InvalidOperationException">The catalogue settings are unsafe or incomplete.</exception>
    public static IServiceCollection AddCommerceApiCatalogue(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        if (!ApiCatalogueOptions.Load(configuration, environment).Enabled)
        {
            return services;
        }

        services.TryAddSingleton(TimeProvider.System);
        _ = services.AddSingleton<ApiCatalogueOptionsProvider>();
        _ = services.AddSingleton<ApiCatalogueStore>();
        _ = services.AddSingleton<ApiCatalogueEndpointRuntime>();
        _ = services.AddSingleton<ApiCatalogueListener>();
        _ = services.AddHostedService(static provider => provider.GetRequiredService<ApiCatalogueListener>());
        return services;
    }
}
