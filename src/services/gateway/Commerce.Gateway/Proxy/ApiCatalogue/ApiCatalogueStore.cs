using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Gateway-owned fetch and cache for the isolated catalogue; one binding-scoped slot per identity.</summary>
internal sealed class ApiCatalogueStore : IDisposable
{
    private readonly ApiCatalogueOptionsProvider _options;
    private readonly TimeProvider _time;
    private readonly ILogger<ApiCatalogueStore> _logger;
    private readonly ConcurrentDictionary<string, ApiCatalogueDocumentSlot> _slots = new(StringComparer.Ordinal);
    private readonly Lock _stateGate = new();
    private readonly Lock _clientGate = new();
    private ApiCatalogueTransport? _transport;
    private long _clientGeneration;
    private volatile bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="ApiCatalogueStore"/> class.</summary>
    /// <param name="options">The live settings provider; every fetch records the active binding generation.</param>
    /// <param name="timeProvider">The clock that owns the fresh and stale cache windows.</param>
    /// <param name="logger">The store logger; it never receives credentials or trust material.</param>
    public ApiCatalogueStore(
        ApiCatalogueOptionsProvider options,
        TimeProvider timeProvider,
        ILogger<ApiCatalogueStore> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _time = timeProvider;
        _logger = logger;
        var initial = options.Capture();
        _clientGeneration = initial.Generation;
        _transport = new ApiCatalogueTransport(initial.Options.Trust);
        _options.Reloaded += OnOptionsReloaded;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _options.Reloaded -= OnOptionsReloaded;
        ApiCatalogueTransport? transport;
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _slots.Clear();
        }

        lock (_clientGate)
        {
            transport = _transport;
            _transport = null;
        }

        transport?.Retire();
    }

    /// <summary>Evicts one identity; a removed key can never be revived from last-good bytes.</summary>
    /// <param name="documentId">The document identity to evict.</param>
    internal void Evict(string documentId)
    {
        lock (_stateGate)
        {
            if (_slots.TryRemove(documentId, out var slot))
            {
                slot.Entry = null;
            }
        }
    }

    /// <summary>Returns the validated bytes for a binding, refreshing under a single in-flight request.</summary>
    /// <param name="binding">The trusted binding resolved from the active allowlist.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The sanitized result.</returns>
    internal async Task<ApiCatalogueDocumentResult> GetAsync(
        ApiCatalogueDocumentBinding binding,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var snapshot = _options.Capture();
#pragma warning disable CA2000 // The store retains ownership; GetAsync returns this lease in its finally block.
        var transport = AcquireTransport(snapshot);
#pragma warning restore CA2000
        if (transport is null)
        {
            return CurrentBindingResult(binding.Id);
        }

        try
        {
            var slot = AcquireSlot(snapshot, binding);
            if (slot is null)
            {
                return CurrentBindingResult(binding.Id);
            }

            await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return IsActive(snapshot, slot, binding)
                    ? await ReadSlotAsync(snapshot, slot, binding, transport.Client, cancellationToken).ConfigureAwait(false)
                    : CurrentBindingResult(binding.Id);
            }
            finally
            {
                _ = slot.Gate.Release();
            }
        }
        finally
        {
            transport.Return();
        }
    }

    internal async Task<byte[]?> ReadIndexAsync(ApiCatalogueOptionsSnapshot snapshot, Uri origin, CancellationToken ct)
    {
#pragma warning disable CA2000 // The store owns the transport and the lease is returned in finally.
        var transport = AcquireTransport(snapshot);
#pragma warning restore CA2000
        if (transport is null)
        {
            return null;
        }

        try
        {
            var address = new Uri(origin, "/openapi/index.json");
            var result = await FetchAsync(transport.Client, address, etag: null, ct).ConfigureAwait(false);
            return result.Bytes;
        }
        finally
        {
            transport.Return();
        }
    }

    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > ApiCatalogueContracts.MaximumDocumentBytes)
        {
            return null;
        }

        var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new MemoryStream();
            await using (buffer.ConfigureAwait(false))
            {
                var chunk = ArrayPool<byte>.Shared.Rent(16 * 1024);
                try
                {
                    while (true)
                    {
                        var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        if (buffer.Length + read > ApiCatalogueContracts.MaximumDocumentBytes)
                        {
                            return null;
                        }

                        await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }

                    return buffer.ToArray();
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }
            }
        }
    }

    private static ApiCatalogueDocumentEntry? CurrentEntry(
        ApiCatalogueDocumentSlot slot,
        ApiCatalogueDocumentBinding binding)
    {
        var entry = slot.Entry;
        if (entry?.Binding.Equals(binding) == false)
        {
            slot.Entry = null;
            return null;
        }

        return entry;
    }

    private static ApiCatalogueDocumentResult StaleOrUnavailable(
        ApiCatalogueDocumentEntry? entry,
        DateTimeOffset now) =>
        entry is not null && now - entry.ValidatedAt <= ApiCatalogueContracts.StaleTtl
            ? ApiCatalogueDocumentResult.Found(entry.Bytes, isStale: true)
            : ApiCatalogueDocumentResult.Unavailable();

    private static ApiCatalogueDocumentResult PublishOutcome(ApiCatalogueDocumentEntry entry) =>
        ApiCatalogueDocumentResult.Found(entry.Bytes, isStale: false);

#pragma warning disable MA0051 // One refresh owns the shared deadline and its protocol fallback.
    private static async Task<ApiCatalogueFetchOutcome> FetchAsync(
        HttpClient client,
        Uri address,
        string? etag,
        CancellationToken cancellationToken)
    {
        // One refresh, including protocol fallback and body reads, has one fixed budget.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ApiCatalogueContracts.FetchTimeout);
        try
        {
            var http1 = await FetchOnceAsync(
                client,
                address,
                etag,
                HttpVersion.Version11,
                HttpVersionPolicy.RequestVersionOrLower,
                deadline.Token).ConfigureAwait(false);
            if (http1.Kind is not (ApiCatalogueFetchKind.Failed or ApiCatalogueFetchKind.ProtocolFailure))
            {
                return http1;
            }

            if (http1.Kind == ApiCatalogueFetchKind.Failed)
            {
                return http1;
            }
        }
        catch (OperationCanceledException)
        {
            return ApiCatalogueFetchOutcome.Failed();
        }
        catch (Exception) when (!deadline.IsCancellationRequested)
        {
            // Try the private listener's HTTP/2 path below.
        }

        if (deadline.IsCancellationRequested)
        {
            return ApiCatalogueFetchOutcome.Failed();
        }

        // Private Commerce listeners may be HTTP/2-only (for example the gRPC host's
        // cleartext listener). Retry a failed HTTP/1 GET with prior-knowledge HTTP/2.
        try
        {
            return await FetchOnceAsync(
                client,
                address,
                etag,
                HttpVersion.Version20,
                HttpVersionPolicy.RequestVersionExact,
                deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return ApiCatalogueFetchOutcome.Failed();
        }
        catch (HttpRequestException)
        {
            return ApiCatalogueFetchOutcome.Failed();
        }
        catch (IOException)
        {
            return ApiCatalogueFetchOutcome.Failed();
        }
        catch (ObjectDisposedException)
        {
            return ApiCatalogueFetchOutcome.Failed();
        }
    }

#pragma warning restore MA0051

    private static async Task<ApiCatalogueFetchOutcome> FetchOnceAsync(
        HttpClient client,
        Uri address,
        string? etag,
        Version version,
        HttpVersionPolicy versionPolicy,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address)
        {
            Version = version,
            VersionPolicy = versionPolicy,
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (etag is not null)
        {
            _ = request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return ApiCatalogueFetchOutcome.NotModified();
        }

        if (response.StatusCode == HttpStatusCode.BadRequest
            && !string.Equals(
                response.Content.Headers.ContentType?.MediaType,
                "application/json",
                StringComparison.OrdinalIgnoreCase))
        {
            // A loopback HTTP/1 request to an HTTP/2-only private listener is
            // rejected with a non-JSON 400 before the document path is handled.
            // JSON 400s are document rejections and are never retried.
            return ApiCatalogueFetchOutcome.ProtocolFailure();
        }

        if (response.StatusCode != HttpStatusCode.OK)
        {
            return ApiCatalogueFetchOutcome.Failed();
        }

        var body = await ReadBoundedAsync(response.Content, cancellationToken).ConfigureAwait(false);
        return !cancellationToken.IsCancellationRequested
            && body is not null
            ? ApiCatalogueFetchOutcome.Success(body, response.Headers.ETag?.ToString())
            : ApiCatalogueFetchOutcome.Failed();
    }

    private async Task<ApiCatalogueDocumentResult> ReadSlotAsync(
        ApiCatalogueOptionsSnapshot snapshot,
        ApiCatalogueDocumentSlot slot,
        ApiCatalogueDocumentBinding binding,
        HttpClient client,
        CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var entry = CurrentEntry(slot, binding);
        if (entry is not null && now - entry.ValidatedAt < ApiCatalogueContracts.FreshTtl)
        {
            return IsActive(snapshot, slot, binding)
                ? ApiCatalogueDocumentResult.Found(entry.Bytes, isStale: false)
                : CurrentBindingResult(binding.Id);
        }

        var etag = entry?.ETag;
        var fetch = await FetchAsync(client, binding.DocumentAddress, etag, cancellationToken).ConfigureAwait(false);
        if (!IsActive(snapshot, slot, binding))
        {
            return CurrentBindingResult(binding.Id);
        }

        if (fetch.Kind == ApiCatalogueFetchKind.Success
            && ApiCatalogueDocumentValidator.TryValidate(fetch.Bytes!, binding, out var stripped))
        {
            var updated = new ApiCatalogueDocumentEntry(
                binding,
                stripped,
                fetch.ETag,
                _time.GetUtcNow());
            return TryPublish(snapshot, slot, binding, updated)
                ? PublishOutcome(updated)
                : CurrentBindingResult(binding.Id);
        }

        if (fetch.Kind == ApiCatalogueFetchKind.NotModified)
        {
            if (entry is null || etag is null)
            {
                return ApiCatalogueDocumentResult.Unavailable();
            }

            var refreshed = new ApiCatalogueDocumentEntry(
                binding,
                entry.Bytes,
                entry.ETag,
                _time.GetUtcNow());
            return TryPublish(snapshot, slot, binding, refreshed)
                ? PublishOutcome(refreshed)
                : CurrentBindingResult(binding.Id);
        }

        return StaleOrUnavailable(entry, _time.GetUtcNow());
    }

    private bool TryPublish(
        ApiCatalogueOptionsSnapshot snapshot,
        ApiCatalogueDocumentSlot slot,
        ApiCatalogueDocumentBinding binding,
        ApiCatalogueDocumentEntry entry)
    {
        lock (_stateGate)
        {
            if (_disposed || !IsActive(snapshot, slot, binding))
            {
                return false;
            }

            slot.Entry = entry;
            if (!_options.IsCurrent(snapshot))
            {
                slot.Entry = null;
                return false;
            }

            return true;
        }
    }

    private bool IsActive(
        ApiCatalogueOptionsSnapshot snapshot,
        ApiCatalogueDocumentSlot slot,
        ApiCatalogueDocumentBinding binding) =>
        _options.IsCurrent(snapshot)
        && slot.Generation == snapshot.Generation
        && slot.Binding.Equals(binding)
        && snapshot.TryGetDocument(binding.Id, out var current)
        && current.Equals(binding)
        && _slots.TryGetValue(binding.Id, out var active)
        && ReferenceEquals(active, slot);

    private ApiCatalogueDocumentResult CurrentBindingResult(string documentId)
    {
        var snapshot = _options.Capture();
        return snapshot.TryGetDocument(documentId, out _)
            ? ApiCatalogueDocumentResult.Unavailable()
            : ApiCatalogueDocumentResult.NotFound();
    }

    private ApiCatalogueTransport? AcquireTransport(ApiCatalogueOptionsSnapshot snapshot)
    {
        ApiCatalogueTransport? retired;
        ApiCatalogueTransport? rented;
        lock (_clientGate)
        {
            if (_disposed || !_options.IsCurrent(snapshot))
            {
                return null;
            }

            if (_clientGeneration == snapshot.Generation && _transport is { } current)
            {
                return current.TryRent() ? current : null;
            }

            retired = _transport;
#pragma warning disable CA2000 // Ownership transfers to the store or is retired on every rejection path below.
            var created = CreateTransport(snapshot.Options.Trust);
#pragma warning restore CA2000
            if (created is null || !_options.IsCurrent(snapshot) || _disposed)
            {
                created?.Retire();
                retired?.Retire();
                _transport = null;
                return null;
            }

            _transport = created;
            _clientGeneration = snapshot.Generation;
            rented = created.TryRent() ? created : null;
        }

        retired?.Retire();
        return rented;
    }

    private ApiCatalogueDocumentSlot? AcquireSlot(
        ApiCatalogueOptionsSnapshot snapshot,
        ApiCatalogueDocumentBinding binding)
    {
        lock (_stateGate)
        {
            if (_disposed
                || !_options.IsCurrent(snapshot)
                || !snapshot.TryGetDocument(binding.Id, out var current)
                || !current.Equals(binding))
            {
                return null;
            }

            if (_slots.TryGetValue(binding.Id, out var existing))
            {
                if (existing.Generation == snapshot.Generation && existing.Binding.Equals(binding))
                {
                    return existing;
                }

                if (existing.Generation > snapshot.Generation)
                {
                    return null;
                }
            }

            var candidate = new ApiCatalogueDocumentSlot(binding, snapshot.Generation);
            _slots[binding.Id] = candidate;
            if (!_options.IsCurrent(snapshot))
            {
                _ = _slots.TryRemove(binding.Id, out _);
                return null;
            }

            return candidate;
        }
    }

    private void OnOptionsReloaded(object? sender, EventArgs e)
    {
        lock (_stateGate)
        {
            if (_disposed)
            {
                return;
            }

            var snapshot = _options.Capture();
            foreach (var pair in _slots)
            {
                if (pair.Value.Generation == snapshot.Generation
                    && snapshot.TryGetDocument(pair.Key, out var current)
                    && pair.Value.Binding.Equals(current))
                {
                    continue;
                }

                if (_slots.TryRemove(pair))
                {
                    pair.Value.Entry = null;
                }
            }
        }
    }

    private ApiCatalogueTransport? CreateTransport(ApiCatalogueTrustPolicy trust)
    {
        try
        {
            return new ApiCatalogueTransport(trust);
        }
        catch (Exception error) when (error is InvalidOperationException
            or CryptographicException
            or IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            ApiCatalogueLog.TrustMaterialUnavailable(_logger, error.Message);
            return null;
        }
    }
}
