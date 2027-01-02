using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Owns the current validated catalogue settings and retires the cache on every reload.</summary>
internal sealed class ApiCatalogueOptionsProvider : IDisposable
{
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<ApiCatalogueOptionsProvider> _logger;
    private readonly IDisposable? _subscription;
    private readonly Lock _reloadGate = new();
    private ApiCatalogueOptionsSnapshot _current;

    /// <summary>Initializes a new instance of the <see cref="ApiCatalogueOptionsProvider"/> class.</summary>
    /// <param name="configuration">Host configuration.</param>
    /// <param name="environment">Host environment.</param>
    /// <param name="logger">The catalogue composition logger; never receives credentials.</param>
    public ApiCatalogueOptionsProvider(
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<ApiCatalogueOptionsProvider> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(logger);
        _configuration = configuration;
        _environment = environment;
        _logger = logger;
        _current = new ApiCatalogueOptionsSnapshot(
            generation: 0,
            ApiCatalogueOptions.Load(configuration, environment));
        _subscription = ChangeToken.OnChange(configuration.GetReloadToken, Reload);
    }

    /// <summary>Raised after every settings publication; the store retires every binding not current in the active snapshot.</summary>
    internal event EventHandler? Reloaded;

    /// <summary>Gets the active settings; a failed reload leaves the catalogue fail-closed and disabled.</summary>
    internal ApiCatalogueOptions Current => Capture().Options;

    /// <summary>Gets the monotonic binding generation; every reload retires all older cache entries.</summary>
    internal long Generation => Capture().Generation;

    /// <inheritdoc/>
    public void Dispose() => _subscription?.Dispose();

    /// <summary>Captures one immutable publication; callers must use it for the whole lease or eviction decision.</summary>
    /// <returns>The settings and generation published together.</returns>
    internal ApiCatalogueOptionsSnapshot Capture() => Volatile.Read(ref _current);

    /// <summary>Checks whether the captured publication is still the active one.</summary>
    /// <param name="snapshot">A publication previously returned by <see cref="Capture"/>.</param>
    /// <returns>True only while no reload has published a newer snapshot.</returns>
    internal bool IsCurrent(ApiCatalogueOptionsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return ReferenceEquals(Volatile.Read(ref _current), snapshot);
    }

    /// <summary>Finds the currently allowlisted binding for one exact document identity.</summary>
    /// <param name="documentId">The request-derived document identity.</param>
    /// <param name="binding">The active binding when the identity is allowlisted.</param>
    /// <returns>True only when the identity is allowlisted in the active settings.</returns>
    internal bool TryGetDocument(string documentId, out ApiCatalogueDocumentBinding binding) =>
        Capture().TryGetDocument(documentId, out binding);

    internal void Publish(ApiCatalogueOptionsSnapshot source, IReadOnlyList<ApiCatalogueDocumentBinding> documents)
    {
        lock (_reloadGate)
        {
            if (!IsCurrent(source) || source.Options.Documents.SequenceEqual(documents))
            {
                return;
            }

            var options = source.Options with { Documents = documents };
            Volatile.Write(ref _current, new ApiCatalogueOptionsSnapshot(source.Generation, options));
        }

        Reloaded?.Invoke(this, EventArgs.Empty);
    }

    private void Reload()
    {
        lock (_reloadGate)
        {
            ApiCatalogueOptions next;
            try
            {
                next = ApiCatalogueOptions.Load(_configuration, _environment);
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or FormatException)
            {
                ApiCatalogueLog.ConfigurationReloadFailed(_logger, error.Message);
                next = ApiCatalogueOptions.Disabled;
            }

            var generation = Volatile.Read(ref _current).Generation + 1;
            Volatile.Write(ref _current, new ApiCatalogueOptionsSnapshot(generation, next));
        }

        Reloaded?.Invoke(this, EventArgs.Empty);
    }
}
