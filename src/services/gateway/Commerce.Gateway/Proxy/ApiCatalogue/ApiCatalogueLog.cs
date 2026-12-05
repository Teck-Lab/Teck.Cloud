using Microsoft.Extensions.Logging;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Source-generated catalogue logs; credentials and document bodies are never logged.</summary>
internal static partial class ApiCatalogueLog
{
    /// <summary>Records a rejected configuration reload and the fail-closed disabled state.</summary>
    /// <param name="logger">The catalogue logger.</param>
    /// <param name="reason">The sanitized validation reason.</param>
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Error,
        Message = "The Commerce API catalogue configuration reload failed; the catalogue is disabled: {Reason}")]
    public static partial void ConfigurationReloadFailed(ILogger logger, string reason);

    /// <summary>Records the actual loopback address bound by the catalogue listener.</summary>
    /// <param name="logger">The loopback listener logger.</param>
    /// <param name="address">The loopback listener address.</param>
    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Information,
        Message = "The Commerce API catalogue listener is bound to {Address}.")]
    public static partial void ListenerBound(ILogger logger, Uri address);

    /// <summary>Records unreadable trust material; the catalogue fails closed and no fetch is attempted.</summary>
    /// <param name="logger">The catalogue store logger.</param>
    /// <param name="reason">The sanitized trust-material failure reason.</param>
    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Error,
        Message = "The Commerce API catalogue trust material could not be loaded; the catalogue fails closed: {Reason}")]
    public static partial void TrustMaterialUnavailable(ILogger logger, string reason);
}
