namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>The outcome of one upstream document refresh.</summary>
internal enum ApiCatalogueFetchKind
{
    /// <summary>A valid document was returned and validated.</summary>
    Success = 0,

    /// <summary>A matching conditional refresh answered <c lang="text">304 Not Modified</c>.</summary>
    NotModified = 1,

    /// <summary>The refresh failed validation, timed out or returned an unacceptable status.</summary>
    Failed = 2,

    /// <summary>The listener rejected the HTTP version before a document response was available.</summary>
    ProtocolFailure = 3,
}
