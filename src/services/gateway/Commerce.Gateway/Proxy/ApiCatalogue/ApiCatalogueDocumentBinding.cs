namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>One trusted catalogue document binding; every component is part of the cache identity.</summary>
/// <param name="Id">The configured document identity.</param>
/// <param name="Service">The owning service.</param>
/// <param name="MajorVersion">The required API major version.</param>
/// <param name="ClusterId">The expected cluster identity.</param>
/// <param name="ClusterOrigin">The trusted cluster origin.</param>
internal sealed record ApiCatalogueDocumentBinding(
    string Id,
    string Service,
    int MajorVersion,
    string ClusterId,
    Uri ClusterOrigin)
{
    /// <summary>Gets the fixed publication path for the document.</summary>
    internal string DocumentPath => "/openapi/" + Id + ".json";

    /// <summary>Gets the exact trusted fetch address; never selected by a request.</summary>
    internal Uri DocumentAddress => new(ClusterOrigin, DocumentPath);
}
