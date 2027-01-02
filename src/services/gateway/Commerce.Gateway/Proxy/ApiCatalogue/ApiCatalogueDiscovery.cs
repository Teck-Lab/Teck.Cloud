using System.Collections.Frozen;
using System.Text.Json;
using SharedKernel.Infrastructure.Hosting;
using Yarp.ReverseProxy.Configuration;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Refreshes on documentation requests using trusted YARP destinations.</summary>
/// <param name="proxy">Installed proxy configuration.</param>
/// <param name="gateway">Selected documentation audience.</param>
/// <param name="settings">Active trust and document bindings.</param>
/// <param name="store">Bounded upstream transport.</param>
/// <param name="clock">Refresh clock.</param>
internal sealed class ApiCatalogueDiscovery(
    IProxyConfigProvider proxy,
    GatewayCatalogue gateway,
    ApiCatalogueOptionsProvider settings,
    ApiCatalogueStore store,
    TimeProvider clock) : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties = false };
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private ApiCatalogueOptionsSnapshot? _last;
    private DateTimeOffset _refreshAfter;

    /// <inheritdoc/>
    public void Dispose() => _refresh.Dispose();

    internal static IReadOnlyList<ApiCatalogueDocumentBinding> Bind(
        byte[] index, string service, Uri origin, string prefix, string audience, ApiCatalogueTrustPolicy trust)
    {
        try
        {
            var bindings = new Dictionary<string, ApiCatalogueDocumentBinding>(StringComparer.Ordinal);
            foreach (var entry in JsonSerializer.Deserialize<ApiDocument[]>(index, Json) ?? [])
            {
                if (entry is null || !string.Equals(entry.Audience, audience, StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(entry.Title) || string.IsNullOrEmpty(entry.Name)
                    || !ApiCatalogueContracts.TryParseDocumentIdentity(entry.Name, out var owner, out var major)
                    || !string.Equals(owner, service + "-" + audience, StringComparison.Ordinal)
                    || !bindings.TryAdd(entry.Name, new ApiCatalogueDocumentBinding(
                        entry.Name, service, major, service, origin, trust, FrozenSet<string>.Empty)
                    {
                        Prefix = prefix,
                        Title = entry.Title,
                    }))
                {
                    return [];
                }
            }

            return [.. bindings.Values];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal async Task RefreshAsync(CancellationToken ct)
    {
        await _refresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var source = settings.Capture();
            if (!source.Options.Enabled || source.Options.ListenUrl is not null
                || (ReferenceEquals(_last, source) && clock.GetUtcNow() < _refreshAfter))
            {
                return;
            }

            var audience = gateway.Admin ? ApiAudience.Admin : ApiAudience.Customer;
            var documents = new List<ApiCatalogueDocumentBinding>();
            foreach (var cluster in proxy.GetConfig().Clusters)
            {
                if (cluster.Metadata is null || !cluster.Metadata.TryGetValue("ApiPrefix", out var prefix)
                    || cluster.Destinations?.Values.FirstOrDefault() is not { } destination)
                {
                    continue;
                }

                var origin = new Uri(destination.Address);
                var index = await store.ReadIndexAsync(source, origin, ct).ConfigureAwait(false);
                if (index is not null)
                {
                    documents.AddRange(Bind(index, cluster.ClusterId, origin, prefix, audience, source.Options.Trust));
                }
            }

            ct.ThrowIfCancellationRequested();
            settings.Publish(source, [.. documents.OrderBy(d => d.Service, StringComparer.Ordinal).ThenBy(d => d.MajorVersion)]);
            _last = settings.Capture();
            _refreshAfter = clock.GetUtcNow() + (documents.Count == 0 ? TimeSpan.FromSeconds(5) : ApiCatalogueContracts.FreshTtl);
        }
        finally
        {
            _ = _refresh.Release();
        }
    }
}
