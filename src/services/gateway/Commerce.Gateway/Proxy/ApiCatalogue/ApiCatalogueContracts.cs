using System.Globalization;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>The catalogue surface constants and the configured document identity grammar.</summary>
internal static class ApiCatalogueContracts
{
    /// <summary>The trusted configuration section that owns the isolated catalogue.</summary>
    internal const string SectionName = "Commerce:ApiCatalog";

    /// <summary>The exact HTTP Basic realm required by the contract.</summary>
    internal const string BasicRealm = "commerce-api-catalogue";

    /// <summary>The exact HTTP Basic user required by the contract.</summary>
    internal const string BasicUser = "catalogue";

    /// <summary>The exact challenge sent with every rejected Basic credential.</summary>
    internal const string BasicChallenge = "Basic realm=\"" + BasicRealm + "\"";

    /// <summary>The only Scalar UI path served by the listener.</summary>
    internal const string ScalarPath = "/scalar";

    /// <summary>The Scalar UI path including its trailing slash.</summary>
#pragma warning disable S1075 // The catalogue route separator is deliberately '/' on every host OS.
    internal const string ScalarTrailingSlashPath = ScalarPath + "/";
#pragma warning restore S1075

    /// <summary>The fixed public document path shape for every allowlisted identity.</summary>
    internal const string OpenApiRoutePattern = "/openapi/{documentName}.json";

    /// <summary>The stale marker required after the 60 second fresh window.</summary>
    internal const string StaleWarning = "110 \"Response is stale\"";

    /// <summary>The 1 MiB ceiling applied to every fetched document.</summary>
    internal const int MaximumDocumentBytes = 1024 * 1024;

    /// <summary>The window in which a validated document is served without an upstream refresh.</summary>
    internal static readonly TimeSpan FreshTtl = TimeSpan.FromSeconds(60);

    /// <summary>The maximum window in which the last validated document may be served stale.</summary>
    internal static readonly TimeSpan StaleTtl = TimeSpan.FromMinutes(10);

    /// <summary>The deadline applied to every upstream refresh.</summary>
    internal static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(2);

    private const string OrdersService = "orders";

    private const string LicensingService = "licensing";

    private const string OrdersPrefix = OrdersService + "-v";

    private const string LicensingPrefix = LicensingService + "-v";

    /// <summary>Parses a configured <c lang="text">&lt;service&gt;-v&lt;major&gt;</c> document identity.</summary>
    /// <param name="value">The configured document identity.</param>
    /// <param name="service">The owning service when the identity is valid.</param>
    /// <param name="majorVersion">The canonical positive major version when the identity is valid.</param>
    /// <returns>True only for a configured service and a canonical positive major version.</returns>
    internal static bool TryParseDocumentIdentity(string? value, out string service, out int majorVersion)
    {
        if (value is not null)
        {
            if (value.StartsWith(OrdersPrefix, StringComparison.Ordinal))
            {
                service = OrdersService;
                return TryParseMajorVersion(value.AsSpan(OrdersPrefix.Length), out majorVersion);
            }

            if (value.StartsWith(LicensingPrefix, StringComparison.Ordinal))
            {
                service = LicensingService;
                return TryParseMajorVersion(value.AsSpan(LicensingPrefix.Length), out majorVersion);
            }
        }

        service = string.Empty;
        majorVersion = 0;
        return false;
    }

    private static bool TryParseMajorVersion(ReadOnlySpan<char> suffix, out int majorVersion)
    {
        majorVersion = 0;
        return !suffix.IsEmpty
            && suffix[0] != '0'
            && int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out majorVersion)
            && majorVersion > 0;
    }
}
