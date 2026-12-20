namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>One sanitized catalogue read outcome; no upstream body or detail is carried on failure.</summary>
internal readonly struct ApiCatalogueDocumentResult
{
    private ApiCatalogueDocumentResult(ApiCatalogueDocumentResultKind kind, byte[]? bytes, bool isStale)
    {
        Kind = kind;
        Bytes = bytes;
        IsStale = isStale;
    }

    /// <summary>Gets the outcome kind.</summary>
    internal ApiCatalogueDocumentResultKind Kind { get; }

    /// <summary>Gets the validated document bytes for <see cref="ApiCatalogueDocumentResultKind.Found"/>.</summary>
    internal byte[]? Bytes { get; }

    /// <summary>Gets a value indicating whether the bytes are being served inside the stale window.</summary>
    internal bool IsStale { get; }

    /// <summary>Creates a found result.</summary>
    /// <param name="bytes">The validated document bytes.</param>
    /// <param name="isStale">Whether the bytes are past the fresh window.</param>
    /// <returns>The found result.</returns>
    internal static ApiCatalogueDocumentResult Found(byte[] bytes, bool isStale) =>
        new(ApiCatalogueDocumentResultKind.Found, bytes, isStale);

    /// <summary>Creates a not-found result for an unknown or removed identity.</summary>
    /// <returns>The not-found result.</returns>
    internal static ApiCatalogueDocumentResult NotFound() =>
        new(ApiCatalogueDocumentResultKind.NotFound, bytes: null, isStale: false);

    /// <summary>Creates a sanitized dependency-unavailable result.</summary>
    /// <returns>The unavailable result.</returns>
    internal static ApiCatalogueDocumentResult Unavailable() =>
        new(ApiCatalogueDocumentResultKind.Unavailable, bytes: null, isStale: false);
}
