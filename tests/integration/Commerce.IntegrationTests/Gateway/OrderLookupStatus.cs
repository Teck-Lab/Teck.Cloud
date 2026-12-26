namespace Commerce.IntegrationTests.Gateway;

/// <summary>The validated outcome of one fake private Licensing lookup.</summary>
internal enum OrderLookupStatus
{
    /// <summary>A valid envelope was returned.</summary>
    Success = 0,

    /// <summary>Licensing reported the stable not-found code.</summary>
    Missing = 1,

    /// <summary>Licensing reported the stable forbidden code.</summary>
    Forbidden = 2,

    /// <summary>The dependency failure is sanitized to unavailable.</summary>
    Failure = 3,
}
