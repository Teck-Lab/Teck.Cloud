namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>One immutable settings publication; the generation and the settings always belong to each other.</summary>
internal sealed class ApiCatalogueOptionsSnapshot
{
    /// <summary>Initializes a new instance of the <see cref="ApiCatalogueOptionsSnapshot"/> class.</summary>
    /// <param name="generation">The monotonic binding generation.</param>
    /// <param name="options">The validated settings published with that generation.</param>
    public ApiCatalogueOptionsSnapshot(long generation, ApiCatalogueOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Generation = generation;
        Options = options;
    }

    /// <summary>Gets the monotonic binding generation.</summary>
    internal long Generation { get; }

    /// <summary>Gets the validated settings published with <see cref="Generation"/>.</summary>
    internal ApiCatalogueOptions Options { get; }

    /// <summary>Finds the allowlisted binding in this exact publication.</summary>
    /// <param name="documentId">The request-derived document identity.</param>
    /// <param name="binding">The binding when this publication allowlists the identity.</param>
    /// <returns>True only when this publication allowlists the identity.</returns>
    internal bool TryGetDocument(string documentId, out ApiCatalogueDocumentBinding binding) =>
        Options.TryGetDocument(documentId, out binding);
}
