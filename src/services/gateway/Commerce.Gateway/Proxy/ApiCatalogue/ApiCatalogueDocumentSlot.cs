namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>One binding-scoped cache slot; concurrent misses wait on the same gate.</summary>
internal sealed class ApiCatalogueDocumentSlot
{
    /// <summary>Initializes a new instance of the <see cref="ApiCatalogueDocumentSlot"/> class.</summary>
    /// <param name="binding">The binding this slot may publish for.</param>
    /// <param name="generation">The binding generation active when the slot was created.</param>
    public ApiCatalogueDocumentSlot(ApiCatalogueDocumentBinding binding, long generation)
    {
        ArgumentNullException.ThrowIfNull(binding);
        Binding = binding;
        Generation = generation;
    }

    /// <summary>Gets the single-flight refresh gate for this identity and generation.</summary>
    internal SemaphoreSlim Gate { get; } = new(initialCount: 1, maxCount: 1);

    /// <summary>Gets the binding this slot may publish for.</summary>
    internal ApiCatalogueDocumentBinding Binding { get; }

    /// <summary>Gets the binding generation active when the slot was created.</summary>
    internal long Generation { get; }

    /// <summary>Gets or sets the last validated entry for this binding generation.</summary>
    internal ApiCatalogueDocumentEntry? Entry { get; set; }
}
