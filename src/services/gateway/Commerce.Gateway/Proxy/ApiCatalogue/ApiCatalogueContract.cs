namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>One frozen service publication identity for a v1 document.</summary>
/// <param name="Service">The owning service name.</param>
/// <param name="MajorVersion">The required API major version.</param>
internal readonly record struct ApiCatalogueContract(string Service, int MajorVersion);
