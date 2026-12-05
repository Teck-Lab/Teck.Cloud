namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>One binding-scoped cache slot; concurrent misses wait on the same gate.</summary>
internal sealed class ApiCatalogueDocumentSlot
{
    /// <summary>Gets the single-flight refresh gate for this identity.</summary>
    internal SemaphoreSlim Gate { get; } = new(initialCount: 1, maxCount: 1);

    /// <summary>Gets or sets the last validated entry for the active binding.</summary>
    internal ApiCatalogueDocumentEntry? Entry { get; set; }
}
