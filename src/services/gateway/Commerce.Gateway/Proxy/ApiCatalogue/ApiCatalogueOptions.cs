using System.Collections.Frozen;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using SharedKernel.Infrastructure.Auth;
using Teck.Cloud.Commerce.Gateway.Composition;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>The validated <c lang="text">Commerce:ApiCatalog</c> settings for the Admin edge only.</summary>
internal sealed class ApiCatalogueOptions
{
    private const string ListenUrlKey = ApiCatalogueContracts.SectionName + ":ListenUrl";
    private const string PasswordKey = ApiCatalogueContracts.SectionName + ":Password";
    private const string CertificatePathKey = ApiCatalogueContracts.SectionName + ":Certificate:Path";
    private const string ClustersKey = ApiCatalogueContracts.SectionName + ":Clusters";
    private const string DocumentsKey = ApiCatalogueContracts.SectionName + ":Documents";
    private const string OperationIdsKey = "OperationIds";
    private const string OriginKey = "Origin";

    /// <summary>Gets a disabled catalogue with no listener and no documents.</summary>
    internal static ApiCatalogueOptions Disabled { get; } = new();

    /// <summary>Gets a value indicating whether the isolated catalogue listener is enabled.</summary>
    internal bool Enabled { get; init; }

    /// <summary>Gets the one-time Basic password; never logged or forwarded.</summary>
    internal string? Password { get; init; }

    /// <summary>Gets the loopback HTTPS listener address.</summary>
    internal Uri? ListenUrl { get; init; }

    /// <summary>Gets the optional PFX certificate path; the Kestrel default certificate is used when absent.</summary>
    internal string? CertificatePath { get; init; }

    /// <summary>Gets the optional PFX certificate password.</summary>
    internal string? CertificatePassword { get; init; }

    /// <summary>Gets the trusted upstream trust policy shared by every document binding.</summary>
    internal ApiCatalogueTrustPolicy Trust { get; init; } = ApiCatalogueTrustPolicy.Disabled;

    /// <summary>Gets the trusted document allowlist, in configuration order.</summary>
    internal IReadOnlyList<ApiCatalogueDocumentBinding> Documents { get; init; } = [];

    /// <summary>Loads and validates the catalogue settings; every defect fails startup.</summary>
    /// <param name="configuration">Host configuration.</param>
    /// <param name="environment">Host environment; the catalogue is refused outside Development and Testing.</param>
    /// <returns>The validated settings, or the disabled settings when the feature is off.</returns>
    /// <exception cref="InvalidOperationException">The feature is enabled with unsafe or incomplete settings.</exception>
    internal static ApiCatalogueOptions Load(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var section = configuration.GetSection(ApiCatalogueContracts.SectionName);
        if (!section.GetValue("Enabled", defaultValue: false))
        {
            return Disabled;
        }

        if (!IsDevelopmentOrTesting(environment.EnvironmentName))
        {
            throw new InvalidOperationException(
                ApiCatalogueContracts.SectionName + ":Enabled is refused outside Development and Testing.");
        }

        var password = section["Password"];
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException(PasswordKey + " is required and must be non-empty when the catalogue is enabled.");
        }

        var certificatePath = section["Certificate:Path"];
        var certificatePassword = section["Certificate:Password"];
        if (string.IsNullOrEmpty(certificatePath) && !string.IsNullOrEmpty(certificatePassword))
        {
            throw new InvalidOperationException(CertificatePathKey + " is required when a certificate password is configured.");
        }

        var transport = ParseTransport(configuration["Commerce:ServiceTransport"] ?? configuration["Commerce:Transport"]);
        var trust = ApiCatalogueTrustPolicy.Load(section.GetSection("Trust"));
        var topology = CommerceGatewayOptions.Load(configuration, environment);
        var fixtureVersions = string.Equals(environment.EnvironmentName, "Testing", StringComparison.OrdinalIgnoreCase);
        return new ApiCatalogueOptions
        {
            Enabled = true,
            Password = password,
            ListenUrl = ParseListenUrl(section["ListenUrl"]),
            CertificatePath = string.IsNullOrEmpty(certificatePath) ? null : certificatePath,
            CertificatePassword = string.IsNullOrEmpty(certificatePassword) ? null : certificatePassword,
            Trust = trust,
            Documents = LoadDocuments(
                section.GetSection("Documents"),
                section.GetSection("Clusters"),
                transport,
                trust,
                topology.OrdersHttpAddress,
                fixtureVersions),
        };
    }

    /// <summary>Finds the configured binding for one exact document identity.</summary>
    /// <param name="documentId">The request-derived document identity.</param>
    /// <param name="binding">The validated binding when the identity is currently allowlisted.</param>
    /// <returns>True only when the identity is allowlisted right now.</returns>
    internal bool TryGetDocument(string documentId, out ApiCatalogueDocumentBinding binding)
    {
        var document = Documents.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, documentId, StringComparison.Ordinal));
        binding = document!;
        return document is not null;
    }

    private static bool IsDevelopmentOrTesting(string environmentName) =>
        string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase)
        || string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase);

    private static Uri ParseListenUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var address)
        && string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
        && address.UserInfo.Length == 0
        && address.Query.Length == 0
        && address.Fragment.Length == 0
        && IsRootPath(address.AbsolutePath)
        && IsLoopbackHost(address.Host)
            ? address
            : throw new InvalidOperationException(
                ListenUrlKey + " must be an absolute HTTPS loopback origin with no path, query, fragment or user information.");

    private static bool IsRootPath(string path) =>
        path.Length == 0 || string.Equals(path, "/", StringComparison.Ordinal);

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
        || string.Equals(host, "[::1]", StringComparison.Ordinal)
        || string.Equals(host, "::1", StringComparison.Ordinal);

    private static FrozenDictionary<string, Uri> LoadClusters(
        IConfigurationSection section,
        IdentityTransport transport,
        Uri ordersOrigin,
        bool fixtureVersions)
    {
        var clusters = new Dictionary<string, Uri>(StringComparer.Ordinal);
        foreach (var child in section.GetChildren())
        {
            var clusterId = child.Key;
            if (!ApiCatalogueContracts.TryParseDocumentIdentity(clusterId, out var service, out var majorVersion))
            {
                throw new InvalidOperationException(
                    ClustersKey + " keys must be canonical <service>-v<major> ClusterId values"
                    + " with service orders or licensing and a canonical positive major version.");
            }

            RequireSupportedVersion(ClustersKey, clusterId, service, majorVersion, fixtureVersions);
            var origin = ParseClusterOrigin(child[OriginKey], transport, clusterId);
            if (string.Equals(clusterId, CommerceEdgeRouteTable.OrdersClusterId, StringComparison.Ordinal)
                && !origin.Equals(ordersOrigin))
            {
                throw new InvalidOperationException(
                    ClustersKey + " entry '" + clusterId + "' must use the authoritative Commerce:Orders:HttpAddress origin '"
                    + ordersOrigin.AbsoluteUri + "'; the catalogue never fetches from a separate document-selected origin.");
            }

            if (!clusters.TryAdd(clusterId, origin))
            {
                throw new InvalidOperationException(ClustersKey + " contains the duplicate ClusterId '" + clusterId + "'.");
            }
        }

        return clusters.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static List<ApiCatalogueDocumentBinding> LoadDocuments(
        IConfigurationSection section,
        IConfigurationSection clustersSection,
        IdentityTransport transport,
        ApiCatalogueTrustPolicy trust,
        Uri ordersOrigin,
        bool fixtureVersions)
    {
        var configured = ReadConfiguredDocuments(section, fixtureVersions);
        var clusters = LoadClusters(clustersSection, transport, ordersOrigin, fixtureVersions);
        var documents = new List<ApiCatalogueDocumentBinding>(configured.Count);
        foreach (var (id, service, majorVersion, child) in configured)
        {
            var clusterId = child["ClusterId"];
            if (string.IsNullOrWhiteSpace(clusterId))
            {
                throw new InvalidOperationException(
                    DocumentsKey + " entry '" + id + "' requires the trusted versioned ClusterId.");
            }

            if (!string.Equals(clusterId, id, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    DocumentsKey + " entry '" + id + "' must use its own versioned ClusterId '"
                    + id + "'; '" + clusterId + "' is not the trusted cluster for this document.");
            }

            if (!clusters.TryGetValue(clusterId, out var clusterOrigin))
            {
                throw new InvalidOperationException(
                    DocumentsKey + " entry '" + id + "' requires the trusted cluster '" + clusterId
                    + "' under " + ClustersKey + "; the catalogue never accepts a document-selected origin.");
            }

            documents.Add(new ApiCatalogueDocumentBinding(
                id,
                service,
                majorVersion,
                clusterId,
                clusterOrigin,
                trust,
                LoadOperationIds(child, id)));
        }

        return documents;
    }

    private static List<(string Id, string Service, int MajorVersion, IConfigurationSection Child)> ReadConfiguredDocuments(
        IConfigurationSection section,
        bool fixtureVersions)
    {
        var configured = new List<(string Id, string Service, int MajorVersion, IConfigurationSection Child)>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in section.GetChildren())
        {
            var id = child["Id"];
            if (id is null || !ApiCatalogueContracts.TryParseDocumentIdentity(id, out var service, out var majorVersion))
            {
                throw new InvalidOperationException(
                    DocumentsKey + " entries must use a configured <service>-v<major> document identity"
                    + " with service orders or licensing and a canonical positive major version.");
            }

            RequireSupportedVersion(DocumentsKey, id, service, majorVersion, fixtureVersions);

            if (!ids.Add(id))
            {
                throw new InvalidOperationException(DocumentsKey + " contains the duplicate document identity '" + id + "'.");
            }

            if (!string.Equals(child["Service"], service, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    DocumentsKey + " entry '" + id + "' must declare service '" + service + "'.");
            }

            if (child.GetValue("MajorVersion", defaultValue: 0) != majorVersion)
            {
                throw new InvalidOperationException(
                    DocumentsKey + " entry '" + id + "' must declare major version "
                    + majorVersion.ToString(CultureInfo.InvariantCulture) + ".");
            }

            configured.Add((id, service, majorVersion, child));
        }

        return configured;
    }

    private static void RequireSupportedVersion(
        string key,
        string identity,
        string service,
        int majorVersion,
        bool fixtureVersions)
    {
        var fixtureVersion = majorVersion == 2
            && string.Equals(service, "orders", StringComparison.Ordinal)
            && fixtureVersions;
        if (majorVersion != 1 && !fixtureVersion)
        {
            throw new InvalidOperationException(
                key + " entry '" + identity + "' uses major version "
                + majorVersion.ToString(CultureInfo.InvariantCulture)
                + "; only the v1 service contracts are authoritative and the isolated orders-v2 fixture is"
                + " permitted only in Testing.");
        }
    }

    private static FrozenSet<string> LoadOperationIds(IConfigurationSection documentSection, string documentId)
    {
        var operationIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operationId in documentSection
            .GetSection(OperationIdsKey)
            .GetChildren()
            .Select(static child => child.Value))
        {
            if (!IsCanonicalOperationId(operationId))
            {
                throw new InvalidOperationException(
                    DocumentsKey + " entry '" + documentId + "' requires a non-empty canonical "
                    + OperationIdsKey + " allowlist.");
            }

            if (!operationIds.Add(operationId!))
            {
                throw new InvalidOperationException(
                    DocumentsKey + " entry '" + documentId + "' contains the duplicate operationId '"
                    + operationId + "'.");
            }
        }

        return operationIds.Count == 0
            ? throw new InvalidOperationException(
                DocumentsKey + " entry '" + documentId + "' requires a non-empty " + OperationIdsKey + " allowlist.")
            : operationIds.ToFrozenSet(StringComparer.Ordinal);
    }

    private static bool IsCanonicalOperationId(string? value) =>
        value is not null
        && value.Length is > 0 and <= 256
        && value.All(static character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.');

    private static Uri ParseClusterOrigin(string? value, IdentityTransport transport, string clusterId) =>
        Uri.TryCreate(value, UriKind.Absolute, out var origin)
        && IsHttpScheme(origin.Scheme)
        && origin.Host.Length != 0
        && origin.UserInfo.Length == 0
        && origin.Query.Length == 0
        && origin.Fragment.Length == 0
        && IsRootPath(origin.AbsolutePath)
        && (transport != IdentityTransport.Https
            || string.Equals(origin.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
            ? origin
            : throw new InvalidOperationException(
                ClustersKey + " entry '" + clusterId
                + "' requires an absolute HTTP(S) origin without path, query, fragment or user information;"
                + " HTTPS is mandatory unless the protected transport is explicitly non-HTTPS.");

    private static bool IsHttpScheme(string scheme) =>
        string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
        || string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.Ordinal);

    private static IdentityTransport ParseTransport(string? value) =>
        string.IsNullOrWhiteSpace(value) ? IdentityTransport.Https : RequiredTransport(value);

    private static IdentityTransport RequiredTransport(string value) =>
        Enum.TryParse<IdentityTransport>(value, ignoreCase: true, out var transport) && Enum.IsDefined(transport)
            ? transport
            : throw new InvalidOperationException("Commerce:ServiceTransport must be Https, AmbientMesh or IsolatedDevelopment.");
}
