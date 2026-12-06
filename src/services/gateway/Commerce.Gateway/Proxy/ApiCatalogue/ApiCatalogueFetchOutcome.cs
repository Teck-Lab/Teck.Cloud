namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>The outcome of one upstream document refresh, never carrying an upstream body.</summary>
internal readonly struct ApiCatalogueFetchOutcome
{
    private ApiCatalogueFetchOutcome(ApiCatalogueFetchKind kind, byte[]? bytes, string? etag)
    {
        Kind = kind;
        Bytes = bytes;
        ETag = etag;
    }

    /// <summary>Gets the refresh outcome kind.</summary>
    internal ApiCatalogueFetchKind Kind { get; }

    /// <summary>Gets the validated, server-stripped document bytes on success.</summary>
    internal byte[]? Bytes { get; }

    /// <summary>Gets the upstream ETag for the next conditional refresh.</summary>
    internal string? ETag { get; }

    /// <summary>Creates the matching conditional <c lang="text">304</c> outcome.</summary>
    /// <returns>The not-modified outcome.</returns>
    internal static ApiCatalogueFetchOutcome NotModified() =>
        new(ApiCatalogueFetchKind.NotModified, bytes: null, etag: null);

    /// <summary>Creates the failed outcome.</summary>
    /// <returns>The failed outcome.</returns>
    internal static ApiCatalogueFetchOutcome Failed() =>
        new(ApiCatalogueFetchKind.Failed, bytes: null, etag: null);

    /// <summary>Creates the failed outcome for an HTTP-version rejection.</summary>
    /// <returns>The protocol-failure outcome.</returns>
    internal static ApiCatalogueFetchOutcome ProtocolFailure() =>
        new(ApiCatalogueFetchKind.ProtocolFailure, bytes: null, etag: null);

    /// <summary>Creates a success outcome.</summary>
    /// <param name="bytes">The validated document bytes.</param>
    /// <param name="etag">The upstream ETag, when present.</param>
    /// <returns>The success outcome.</returns>
    internal static ApiCatalogueFetchOutcome Success(byte[] bytes, string? etag) =>
        new(ApiCatalogueFetchKind.Success, bytes, etag);
}
