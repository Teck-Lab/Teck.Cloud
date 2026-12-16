using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Captures the private TLS listener address from the catalogue's structured startup event.</summary>
internal static class CatalogueBoundAddress
{
    internal static void Attach(IServiceCollection services)
    {
        _ = services.AddSingleton(static provider => new Capture(
            provider.GetRequiredService<ILoggerFactory>().CreateLogger<ApiCatalogueListener>()));
        _ = services.AddSingleton<ILogger<ApiCatalogueListener>>(static provider => provider.GetRequiredService<Capture>());
    }

    internal static Uri Read(WebApplication application) => application.Services.GetRequiredService<Capture>().GetAddress();

    private sealed class Capture(ILogger logger) : ILogger<ApiCatalogueListener>
    {
        private readonly Lock _gate = new();
        private Uri? _address;
        private bool _invalid;

        /// <inheritdoc/>
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => logger.BeginScope(state);

        /// <inheritdoc/>
        public bool IsEnabled(LogLevel logLevel) =>
            logLevel == LogLevel.Information || logger.IsEnabled(logLevel);

        /// <inheritdoc/>
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == 2)
            {
                CaptureAddress(state);
            }

            if (logger.IsEnabled(logLevel))
            {
                logger.Log(logLevel, eventId, state, exception, formatter);
            }
        }

        internal Uri GetAddress()
        {
            lock (_gate)
            {
                return !_invalid && _address is not null
                    ? _address
                    : throw new InvalidOperationException("The catalogue did not report one valid HTTPS bind on 127.0.0.1 with a nonzero port.");
            }
        }

        private void CaptureAddress<TState>(TState state)
        {
            lock (_gate)
            {
                if (state is not IReadOnlyList<KeyValuePair<string, object?>> values)
                {
                    _invalid = true;
                    return;
                }

                foreach (var item in values)
                {
                    if (!string.Equals(item.Key, "Address", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (item.Value is not Uri address || !BoundLoopback.IsLoopback(address, Uri.UriSchemeHttps)
                        || (_address is not null && _address != address))
                    {
                        _invalid = true;
                    }
                    else
                    {
                        _address = address;
                    }

                    return;
                }

                _invalid = true;
            }
        }
    }
}
