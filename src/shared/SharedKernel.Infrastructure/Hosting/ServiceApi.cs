using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using FastEndpoints;
using FastEndpoints.Swagger;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Infrastructure.Http;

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
    /// <param name="releases">Maximum endpoint version for each published release group.</param>
    /// <param name="endpoints">Source-generated endpoint discovery list, if the service has HTTP operations.</param>
    /// <exception cref="ArgumentException">The service name or release list is invalid.</exception>
    public static void AddServiceApi(this IServiceCollection services, string service, string title, int[] releases, params List<Type>[] endpoints)
    {
        ArgumentNullException.ThrowIfNull(releases);
        if (!IsValidServiceName(service))
        {
            throw new ArgumentException("Expected a lowercase service slug.", nameof(service));
        }

        if (releases.Length == 0 || releases.Any(static major => major <= 0) || releases.ToHashSet().Count != releases.Length)
        {
            throw new ArgumentException("Specify distinct positive release versions.", nameof(releases));
        }

        List<Type>[] discovery = [[typeof(ServiceDocumentEndpoint)], .. endpoints];
        _ = services.AddFastEndpoints(discovery);
        var ids = new List<string>();
        var publications = new List<ApiDocument>();
        foreach (var major in releases)
        {
            var id = service + "-v" + major.ToString(CultureInfo.InvariantCulture);
            ids.Add(id);
            AddRelease(services, title, major, id);
            foreach (var audience in new[] { ApiAudience.Admin, ApiAudience.Customer })
            {
                var name = string.Create(CultureInfo.InvariantCulture, $"{service}-{audience}-v{major}");
                var label = string.Create(CultureInfo.InvariantCulture, $"{title} \u2014 v{major}");
                publications.Add(new ApiDocument(name, label, audience));
                ids.Add(name);
                AddRelease(services, label, major, name, audience);
            }
        }

        _ = services.AddSingleton(new Documents(ids.ToFrozenSet(StringComparer.Ordinal), publications));
    }

    /// <summary>Checks the service component shared by document producers and the gateway.</summary>
    /// <param name="service">The service name without the release suffix.</param>
    /// <returns>True for lowercase ASCII names with digits and single hyphen separators.</returns>
    public static bool IsValidServiceName(string? service) =>
        !string.IsNullOrEmpty(service)
        && char.IsAsciiLetterLower(service[0])
        && service[^1] != '-'
        && !service.Contains("--", StringComparison.Ordinal)
        && service.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    /// <summary>Maps endpoints with the same versioning policy on every listener.</summary>
    /// <param name="app">The service application.</param>
    /// <param name="addSerializerContexts">Registers generated HTTP serializers from the host assembly.</param>
    public static void UseServiceApi(
        this WebApplication app,
        Action<JsonSerializerOptions>? addSerializerContexts = null)
    {
        // FastEndpoints initializes configuration once per process, even when tests host multiple apps.
        _ = app.UseFastEndpoints(config =>
        {
            config.Versioning.Prefix = "v";
            config.Versioning.RouteTemplate = "{version}";
            if (addSerializerContexts is not null)
            {
                var json = config.Serializer.Options;
                json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                json.PropertyNameCaseInsensitive = false;
                json.NumberHandling = JsonNumberHandling.Strict;
                json.AllowDuplicateProperties = false;
                json.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
                json.RespectNullableAnnotations = true;
                addSerializerContexts(json);
            }

            config.Errors.UseProblemDetails(static options =>
                options.ResponseBuilder = static (failures, _, status) => ValidationProblems.FromRequest(failures, status));
        });
    }

    private static void AddRelease(IServiceCollection services, string title, int major, string id, string? audience = null)
    {
        _ = services.SwaggerDocument(options =>
        {
            options.ExcludeNonFastEndpoints = true;
            options.MaxEndpointVersion = major;
            if (audience is not null)
            {
                options.EndpointFilter = endpoint => endpoint.EndpointTags?.Contains(audience) == true;
            }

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

    internal sealed record Documents(FrozenSet<string> Ids, IReadOnlyList<ApiDocument> Publications);
}
