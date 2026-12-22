namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>One validated document and its upstream validators, bound to exactly one cache identity.</summary>
/// <param name="binding">The binding that produced these bytes.</param>
/// <param name="bytes">The validated, server-stripped document bytes.</param>
/// <param name="etag">The upstream ETag sent with a conditional refresh, when present.</param>
/// <param name="validatedAt">The last validated 200 or matching 304 timestamp.</param>
internal sealed class ApiCatalogueDocumentEntry(
    ApiCatalogueDocumentBinding binding,
    byte[] bytes,
    string? etag,
    DateTimeOffset validatedAt)
{
    /// <summary>Gets the binding that produced these bytes.</summary>
    internal ApiCatalogueDocumentBinding Binding { get; } = binding;

    /// <summary>Gets the validated, server-stripped document bytes.</summary>
    internal byte[] Bytes { get; } = bytes;

    /// <summary>Gets the upstream ETag sent with a conditional refresh, when present.</summary>
    internal string? ETag { get; } = etag;

    /// <summary>Gets or sets the last validated 200 or matching 304 timestamp.</summary>
    internal DateTimeOffset ValidatedAt { get; set; } = validatedAt;
}
