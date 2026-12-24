using System.Globalization;
using FastEndpoints;
using FastEndpoints.Swagger;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace SharedKernel.Infrastructure.Hosting;

/// <summary>Versioned FastEndpoints services with a private, service-owned OpenAPI document.</summary>
public static class ServiceApi
{
    /// <summary>Initial release group for HTTP endpoints.</summary>
    public const int V1 = 1;

    /// <summary>Registers a service's endpoints and generates its catalogue entry from the same release group.</summary>
    /// <param name="services">Host services.</param>
    /// <param name="service">Stable service identifier.</param>
    /// <param name="title">API display name.</param>
    /// <param name="major">Highest endpoint version in this release.</param>
    /// <param name="endpoints">Source-generated endpoint discovery list, if the service has HTTP operations.</param>
    public static void AddServiceApi(this IServiceCollection services, string service, string title, int major, params List<Type>[] endpoints)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(service);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(major);
        var version = major.ToString(CultureInfo.InvariantCulture);
        var id = service + "-v" + version;
        _ = services.AddSingleton(new DocumentIdentity(id));
        List<Type>[] discovery = [[typeof(ServiceDocumentEndpoint)], .. endpoints];
        _ = services.AddFastEndpoints(discovery);
        _ = services.SwaggerDocument(options =>
        {
            options.ExcludeNonFastEndpoints = true;
            options.MaxEndpointVersion = major;
            options.DocumentSettings = settings =>
            {
                settings.DocumentName = id;
                settings.Title = title;
                settings.Version = new Version(major, 0, 0).ToString();
                settings.PostProcess = document =>
                {
                    document.ExtensionData ??= new Dictionary<string, object?>(StringComparer.Ordinal);
                    document.ExtensionData["x-teck-document-id"] = id;
                    if (document.Paths.Count == 0)
                    {
                        // NSwag omits empty collections. OpenAPI 3.0 still requires paths on an RPC-only service.
                        document.ExtensionData["paths"] = document.Paths;
                    }
                };
            };
        });
    }

    /// <summary>Maps endpoints with the same versioning policy on every listener.</summary>
    /// <param name="app">The service application.</param>
    public static void UseServiceApi(this WebApplication app)
    {
        // FastEndpoints initializes configuration once per process, even when tests host multiple apps.
        _ = app.UseFastEndpoints(config =>
        {
            config.Versioning.Prefix = "v";
            config.Versioning.RouteTemplate = "{version}";
            config.Errors.UseProblemDetails();
        });
    }

    internal sealed record DocumentIdentity(string Id);
}
