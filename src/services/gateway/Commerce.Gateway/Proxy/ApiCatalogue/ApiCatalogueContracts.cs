using System.Collections.Frozen;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>The frozen v1 catalogue identities and the catalogue surface constants.</summary>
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

    private static readonly FrozenDictionary<string, ApiCatalogueContract> Contracts =
        new Dictionary<string, ApiCatalogueContract>(StringComparer.Ordinal)
        {
            ["orders-v1"] = new ApiCatalogueContract("orders", 1),
            ["licensing-v1"] = new ApiCatalogueContract("licensing", 1),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Gets the only document identities the catalogue may ever expose.</summary>
    internal static IReadOnlyDictionary<string, ApiCatalogueContract> Documents => Contracts;
}
