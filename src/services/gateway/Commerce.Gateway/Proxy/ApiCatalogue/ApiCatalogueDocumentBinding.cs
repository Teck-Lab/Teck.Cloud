namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>One trusted catalogue document binding; every component is part of the cache identity.</summary>
/// <param name="Id">The configured document identity.</param>
/// <param name="Service">The owning service.</param>
/// <param name="MajorVersion">The required API major version.</param>
/// <param name="ClusterId">The expected cluster identity.</param>
/// <param name="ClusterOrigin">The fixed origin derived from the trusted versioned cluster registration.</param>
/// <param name="Trust">The trusted upstream policy that scopes every fetch and cached byte.</param>
/// <param name="OperationIds">The trusted, non-empty operation-id allowlist for this binding.</param>
internal sealed record ApiCatalogueDocumentBinding(
    string Id,
    string Service,
    int MajorVersion,
    string ClusterId,
    Uri ClusterOrigin,
    ApiCatalogueTrustPolicy Trust,
    IReadOnlySet<string> OperationIds)
{
    internal IReadOnlyDictionary<string, string> OperationLocations { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    internal string? Prefix { get; init; }

    internal string Title { get; init; } = Id;

    /// <summary>Gets the fixed publication path for the document.</summary>
    internal string DocumentPath => "/openapi/" + Id + ".json";

    /// <summary>Gets the exact trusted fetch address; never selected by a request.</summary>
    internal Uri DocumentAddress => new(ClusterOrigin, DocumentPath);

    /// <inheritdoc/>
    public bool Equals(ApiCatalogueDocumentBinding? other) =>
        other is not null
        && string.Equals(Id, other.Id, StringComparison.Ordinal)
        && string.Equals(Service, other.Service, StringComparison.Ordinal)
        && MajorVersion == other.MajorVersion
        && string.Equals(ClusterId, other.ClusterId, StringComparison.Ordinal)
        && Equals(ClusterOrigin, other.ClusterOrigin)
        && string.Equals(Trust.TrustFingerprint, other.Trust.TrustFingerprint, StringComparison.Ordinal)
        && string.Equals(Prefix, other.Prefix, StringComparison.Ordinal)
        && string.Equals(Title, other.Title, StringComparison.Ordinal)
        && OperationIds.SetEquals(other.OperationIds);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(Id, Service, MajorVersion, ClusterId, ClusterOrigin, Trust.TrustFingerprint);
}
