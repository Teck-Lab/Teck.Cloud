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
    private readonly Lock _clientGate = new();
    private ApiCatalogueTransport? _transport;
    private long _clientGeneration;
    private bool _disposed;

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
        _clientGeneration = options.Generation;
        _transport = new ApiCatalogueTransport(options.Current.Trust);
        _options.Reloaded += OnOptionsReloaded;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _options.Reloaded -= OnOptionsReloaded;
        ApiCatalogueTransport? transport;
        lock (_clientGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            transport = _transport;
            _transport = null;
            _slots.Clear();
        }

        transport?.Retire();
    }

    /// <summary>Evicts one identity; a removed key can never be revived from last-good bytes.</summary>
    /// <param name="documentId">The document identity to evict.</param>
    internal void Evict(string documentId)
    {
        if (_slots.TryRemove(documentId, out var slot))
        {
            slot.Entry = null;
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
        var generation = _options.Generation;
        var transport = AcquireTransport(generation);
        if (transport is null)
        {
            return CurrentBindingResult(binding.Id);
        }

        try
        {
            var slot = AcquireSlot(binding, generation);
            await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return IsActive(slot, binding, generation)
                    ? await ReadSlotAsync(slot, binding, generation, transport.Client, cancellationToken).ConfigureAwait(false)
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

    private static ApiCatalogueDocumentResult Publish(
        ApiCatalogueDocumentSlot slot,
        ApiCatalogueDocumentBinding binding,
        ApiCatalogueFetchOutcome fetch,
        DateTimeOffset now)
    {
        var updated = new ApiCatalogueDocumentEntry(
            binding,
            fetch.Bytes!,
            fetch.ETag,
            now);
        slot.Entry = updated;
        return ApiCatalogueDocumentResult.Found(updated.Bytes, isStale: false);
    }

#pragma warning disable MA0051 // One refresh owns the shared deadline and its protocol fallback.
    private static async Task<ApiCatalogueFetchOutcome> FetchAsync(
        HttpClient client,
        ApiCatalogueDocumentBinding binding,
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
                binding,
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
                binding,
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
        ApiCatalogueDocumentBinding binding,
        string? etag,
        Version version,
        HttpVersionPolicy versionPolicy,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, binding.DocumentAddress)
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
        return body is not null && ApiCatalogueDocumentValidator.TryValidate(body, binding, out var stripped)
            ? ApiCatalogueFetchOutcome.Success(stripped, response.Headers.ETag?.ToString())
            : ApiCatalogueFetchOutcome.Failed();
    }

    private async Task<ApiCatalogueDocumentResult> ReadSlotAsync(
        ApiCatalogueDocumentSlot slot,
        ApiCatalogueDocumentBinding binding,
        long generation,
        HttpClient client,
        CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var entry = CurrentEntry(slot, binding);
        if (entry is not null && now - entry.ValidatedAt < ApiCatalogueContracts.FreshTtl)
        {
            return IsActive(slot, binding, generation)
                ? ApiCatalogueDocumentResult.Found(entry.Bytes, isStale: false)
                : CurrentBindingResult(binding.Id);
        }

        var etag = entry?.ETag;
        var fetch = await FetchAsync(client, binding, etag, cancellationToken).ConfigureAwait(false);
        if (!IsActive(slot, binding, generation))
        {
            return CurrentBindingResult(binding.Id);
        }

        if (fetch.Kind == ApiCatalogueFetchKind.Success)
        {
            return Publish(slot, binding, fetch, _time.GetUtcNow());
        }

        if (fetch.Kind == ApiCatalogueFetchKind.NotModified)
        {
            if (entry is null || etag is null)
            {
                return ApiCatalogueDocumentResult.Unavailable();
            }

            entry.ValidatedAt = _time.GetUtcNow();
            return ApiCatalogueDocumentResult.Found(entry.Bytes, isStale: false);
        }

        return StaleOrUnavailable(entry, _time.GetUtcNow());
    }

    private bool IsActive(ApiCatalogueDocumentSlot slot, ApiCatalogueDocumentBinding binding, long generation) =>
        _options.Generation == generation
        && _options.TryGetDocument(binding.Id, out var current)
        && current.Equals(binding)
        && _slots.TryGetValue(binding.Id, out var active)
        && ReferenceEquals(active, slot);

    private ApiCatalogueDocumentResult CurrentBindingResult(string documentId) =>
        _options.TryGetDocument(documentId, out _)
            ? ApiCatalogueDocumentResult.Unavailable()
            : ApiCatalogueDocumentResult.NotFound();

    private ApiCatalogueTransport? AcquireTransport(long generation)
    {
        ApiCatalogueTransport? retired;
        ApiCatalogueTransport? rented;
        lock (_clientGate)
        {
            if (_disposed)
            {
                return null;
            }

            if (_clientGeneration == generation && _transport is { } current)
            {
                return current.TryRent() ? current : null;
            }

            if (_options.Generation != generation)
            {
                return null;
            }

            retired = _transport;
            _transport = CreateTransport();
            if (_transport is null)
            {
                retired?.Retire();
                return null;
            }

            _clientGeneration = generation;
            rented = _transport.TryRent() ? _transport : null;
        }

        retired?.Retire();
        return rented;
    }

    private ApiCatalogueDocumentSlot AcquireSlot(ApiCatalogueDocumentBinding binding, long generation)
    {
        while (true)
        {
            if (_slots.TryGetValue(binding.Id, out var existing)
                && existing.Generation == generation
                && existing.Binding.Equals(binding))
            {
                return existing;
            }

            var candidate = new ApiCatalogueDocumentSlot(binding, generation);
            if (!_slots.TryGetValue(binding.Id, out existing))
            {
                if (_slots.TryAdd(binding.Id, candidate))
                {
                    return candidate;
                }

                continue;
            }

            if (existing.Generation == generation && existing.Binding.Equals(binding))
            {
                return existing;
            }

            if (_slots.TryUpdate(binding.Id, candidate, existing))
            {
                return candidate;
            }
        }
    }

    private void OnOptionsReloaded(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var options = _options.Current;
        var generation = _options.Generation;
        foreach (var pair in _slots)
        {
            if (pair.Value.Generation == generation
                && options.TryGetDocument(pair.Key, out var current)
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

    private ApiCatalogueTransport? CreateTransport()
    {
        try
        {
            return new ApiCatalogueTransport(_options.Current.Trust);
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
