using System.Globalization;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Holds the actual bound loopback endpoint and rejects every other Host header.</summary>
internal sealed class ApiCatalogueEndpointRuntime
{
    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    private readonly Lock _gate = new();
    private int _port;

    /// <summary>Records the address Kestrel actually bound; only that loopback port is admitted.</summary>
    /// <param name="address">The bound HTTPS loopback address.</param>
    internal void Bind(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        lock (_gate)
        {
            _port = address.Port;
        }
    }

    /// <summary>Checks the request Host header against the bound loopback endpoint.</summary>
    /// <param name="hostHeader">The raw Host header value.</param>
    /// <returns>True only for the bound host and port, or the host alone on the HTTPS default port.</returns>
    internal bool IsAllowedHost(string? hostHeader)
    {
        if (string.IsNullOrEmpty(hostHeader))
        {
            return false;
        }

        lock (_gate)
        {
            if (_port == 0)
            {
                return false;
            }

            foreach (var host in LoopbackHosts)
            {
                var withPort = host + ":" + _port.ToString(CultureInfo.InvariantCulture);
                if (string.Equals(hostHeader, withPort, StringComparison.OrdinalIgnoreCase)
                    || (_port == 443 && string.Equals(hostHeader, host, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
