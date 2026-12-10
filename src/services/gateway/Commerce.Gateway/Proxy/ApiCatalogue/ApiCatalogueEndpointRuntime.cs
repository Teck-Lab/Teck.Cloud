using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Holds the actual bound loopback endpoint and rejects every other Host header or connection.</summary>
internal sealed class ApiCatalogueEndpointRuntime
{
    private static readonly string[] LoopbackHosts = ["localhost", "127.0.0.1", "[::1]"];

    private readonly Lock _gate = new();
    private int _port;

    /// <summary>Records the address Kestrel actually bound; only that loopback port is admitted.</summary>
    /// <param name="address">The bound HTTPS loopback address.</param>
    /// <exception cref="InvalidOperationException">The bound address is not a loopback endpoint.</exception>
    internal void Bind(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.Port == 0 || !IsLoopbackHost(address.Host))
        {
            throw new InvalidOperationException(
                "The Commerce API catalogue listener must bind a concrete loopback address and port.");
        }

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

    /// <summary>Checks the actual TCP connection: both peers must be loopback on the bound port.</summary>
    /// <param name="connection">The request connection metadata supplied by the server.</param>
    /// <returns>True only for a loopback-to-loopback connection on the bound catalogue port.</returns>
    internal bool IsAllowedConnection(ConnectionInfo connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return IsAllowedConnection(connection.LocalIpAddress, connection.RemoteIpAddress, connection.LocalPort);
    }

    /// <summary>Checks raw connection metadata; exposed to tests without an abstract ASP.NET connection instance.</summary>
    /// <param name="localAddress">The local endpoint address.</param>
    /// <param name="remoteAddress">The remote endpoint address.</param>
    /// <param name="localPort">The local endpoint port.</param>
    /// <returns>True only for a loopback-to-loopback connection on the bound catalogue port.</returns>
    internal bool IsAllowedConnection(IPAddress? localAddress, IPAddress? remoteAddress, int localPort)
    {
        lock (_gate)
        {
            return _port != 0
                && localPort == _port
                && IsLoopback(localAddress)
                && IsLoopback(remoteAddress);
        }
    }

    private static bool IsLoopback(IPAddress? address) =>
        address is not null
        && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private static bool IsLoopbackHost(string host) =>
        LoopbackHosts.Contains(host, StringComparer.OrdinalIgnoreCase)
        || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase);
}
