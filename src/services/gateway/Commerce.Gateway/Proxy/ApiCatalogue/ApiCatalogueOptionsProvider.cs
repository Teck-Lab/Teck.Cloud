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
    private ApiCatalogueOptions _current;
    private long _generation;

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
        _current = ApiCatalogueOptions.Load(configuration, environment);
        _subscription = ChangeToken.OnChange(configuration.GetReloadToken, Reload);
    }

    /// <summary>Raised after every reload; the store retires every binding not current in the new generation.</summary>
    internal event EventHandler? Reloaded;

    /// <summary>Gets the active settings; a failed reload leaves the catalogue fail-closed and disabled.</summary>
    internal ApiCatalogueOptions Current => Volatile.Read(ref _current);

    /// <summary>Gets the monotonic binding generation; every reload retires all older cache entries.</summary>
    internal long Generation => Interlocked.Read(ref _generation);

    /// <inheritdoc/>
    public void Dispose() => _subscription?.Dispose();

    /// <summary>Finds the currently allowlisted binding for one exact document identity.</summary>
    /// <param name="documentId">The request-derived document identity.</param>
    /// <param name="binding">The active binding when the identity is allowlisted.</param>
    /// <returns>True only when the identity is allowlisted in the active settings.</returns>
    internal bool TryGetDocument(string documentId, out ApiCatalogueDocumentBinding binding) =>
        Current.TryGetDocument(documentId, out binding);

    private void Reload()
    {
        lock (_reloadGate)
        {
            try
            {
                var next = ApiCatalogueOptions.Load(_configuration, _environment);
                Volatile.Write(ref _current, next);
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or FormatException)
            {
                ApiCatalogueLog.ConfigurationReloadFailed(_logger, error.Message);
                Volatile.Write(ref _current, ApiCatalogueOptions.Disabled);
            }
            finally
            {
                _ = Interlocked.Increment(ref _generation);
            }
        }

        Reloaded?.Invoke(this, EventArgs.Empty);
    }
}
