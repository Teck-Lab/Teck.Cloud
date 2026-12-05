using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Gateway-owned fetch and cache for the isolated catalogue; one binding-scoped slot per identity.</summary>
internal sealed class ApiCatalogueStore : IDisposable
{
    private readonly ApiCatalogueOptionsProvider _options;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, ApiCatalogueDocumentSlot> _slots = new(StringComparer.Ordinal);
    private readonly SocketsHttpHandler _handler;
    private readonly HttpClient _client;

    /// <summary>Initializes a new instance of the <see cref="ApiCatalogueStore"/> class.</summary>
    /// <param name="options">The live settings provider; every fetch records the active binding generation.</param>
    /// <param name="timeProvider">The clock that owns the fresh and stale cache windows.</param>
    public ApiCatalogueStore(ApiCatalogueOptionsProvider options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        _options = options;
        _time = timeProvider;
        _handler = CreateHandler();
        _client = new HttpClient(_handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _client.Dispose();
        _handler.Dispose();
    }

    /// <summary>Evicts one identity; a removed key can never be revived from last-good bytes.</summary>
    /// <param name="documentId">The document identity to evict.</param>
    internal void Evict(string documentId) => _slots.TryRemove(documentId, out _);

    /// <summary>Returns the validated bytes for a binding, refreshing under a single in-flight request.</summary>
    /// <param name="binding">The trusted binding resolved from the active allowlist.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The sanitized result.</returns>
    internal async Task<ApiCatalogueDocumentResult> GetAsync(
        ApiCatalogueDocumentBinding binding,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var slot = _slots.GetOrAdd(binding.Id, static _ => new ApiCatalogueDocumentSlot());
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadSlotAsync(slot, binding, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = slot.Gate.Release();
        }
    }

    private static SocketsHttpHandler CreateHandler() =>
        new()
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = ApiCatalogueContracts.FetchTimeout,
            MaxConnectionsPerServer = 2,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false,
            UseProxy = false,
        };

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
        if (slot.Entry?.Binding.Equals(binding) == false)
        {
            slot.Entry = null;
        }

        return slot.Entry;
    }

    private static ApiCatalogueDocumentResult StaleOrUnavailable(
        ApiCatalogueDocumentEntry? entry,
        DateTimeOffset now) =>
        entry is not null && now - entry.ValidatedAt <= ApiCatalogueContracts.StaleTtl
            ? ApiCatalogueDocumentResult.Found(entry.Bytes, isStale: true)
            : ApiCatalogueDocumentResult.Unavailable();

    private ApiCatalogueDocumentResult Publish(
        ApiCatalogueDocumentSlot slot,
        ApiCatalogueDocumentBinding binding,
        ApiCatalogueFetchOutcome fetch)
    {
        var updated = new ApiCatalogueDocumentEntry(
            binding,
            fetch.Bytes!,
            fetch.ETag,
            _time.GetUtcNow());
        slot.Entry = updated;
        return ApiCatalogueDocumentResult.Found(updated.Bytes, isStale: false);
    }

    private async Task<ApiCatalogueDocumentResult> ReadSlotAsync(
        ApiCatalogueDocumentSlot slot,
        ApiCatalogueDocumentBinding binding,
        CancellationToken cancellationToken)
    {
        var generation = _options.Generation;
        if (!IsCurrent(binding, generation))
        {
            return CurrentBindingResult(binding.Id);
        }

        var now = _time.GetUtcNow();
        var entry = CurrentEntry(slot, binding);
        if (entry is not null && now - entry.ValidatedAt < ApiCatalogueContracts.FreshTtl)
        {
            return ApiCatalogueDocumentResult.Found(entry.Bytes, isStale: false);
        }

        var etag = entry?.ETag;
        var fetch = await FetchAsync(binding, etag, cancellationToken).ConfigureAwait(false);
        if (fetch.Kind == ApiCatalogueFetchKind.Success)
        {
            return IsCurrent(binding, generation)
                ? Publish(slot, binding, fetch)
                : CurrentBindingResult(binding.Id);
        }

        if (fetch.Kind == ApiCatalogueFetchKind.NotModified)
        {
            if (entry is null || etag is null)
            {
                return entry is null || !IsCurrent(binding, generation)
                    ? CurrentBindingResult(binding.Id)
                    : ApiCatalogueDocumentResult.Unavailable();
            }

            if (!IsCurrent(binding, generation))
            {
                return CurrentBindingResult(binding.Id);
            }

            entry.ValidatedAt = _time.GetUtcNow();
            return ApiCatalogueDocumentResult.Found(entry.Bytes, isStale: false);
        }

        return StaleOrUnavailable(entry, now);
    }

    private bool IsCurrent(ApiCatalogueDocumentBinding binding, long generation) =>
        _options.Generation == generation
        && _options.TryGetDocument(binding.Id, out var current)
        && current.Equals(binding);

    private ApiCatalogueDocumentResult CurrentBindingResult(string documentId) =>
        _options.TryGetDocument(documentId, out _)
            ? ApiCatalogueDocumentResult.Unavailable()
            : ApiCatalogueDocumentResult.NotFound();

    private async Task<ApiCatalogueFetchOutcome> FetchAsync(
        ApiCatalogueDocumentBinding binding,
        string? etag,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, binding.DocumentAddress);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (etag is not null)
        {
            _ = request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ApiCatalogueContracts.FetchTimeout);
        try
        {
            using var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return ApiCatalogueFetchOutcome.NotModified();
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                return ApiCatalogueFetchOutcome.Failed();
            }

            var body = await ReadBoundedAsync(response.Content, deadline.Token).ConfigureAwait(false);
            return body is not null && ApiCatalogueDocumentValidator.TryValidate(body, binding, out var stripped)
                ? ApiCatalogueFetchOutcome.Success(stripped, response.Headers.ETag?.ToString())
                : ApiCatalogueFetchOutcome.Failed();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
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
    }
}
