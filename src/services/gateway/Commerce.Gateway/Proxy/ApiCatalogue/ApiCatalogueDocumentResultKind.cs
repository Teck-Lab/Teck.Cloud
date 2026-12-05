namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>The only three outcomes the catalogue may publish.</summary>
internal enum ApiCatalogueDocumentResultKind
{
    /// <summary>A validated document is available.</summary>
    Found = 0,

    /// <summary>The document identity is unknown or no longer allowlisted.</summary>
    NotFound = 1,

    /// <summary>No valid document exists inside the permitted stale window.</summary>
    Unavailable = 2,
}
