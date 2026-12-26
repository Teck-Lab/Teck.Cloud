using System.Net;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;

namespace SharedKernel.Infrastructure.Hosting;

/// <summary>A service listener selected from host configuration.</summary>
/// <param name="Address">Local bind address.</param>
/// <param name="Port">Configured local port.</param>
/// <param name="Cleartext">Whether to require a loopback socket instead of TLS.</param>
public sealed record ServiceListener(IPAddress Address, int Port, bool Cleartext)
{
    /// <summary>Checks the actual connection before accepting a request on this listener.</summary>
    /// <param name="context">Incoming request context.</param>
    /// <returns>Whether both the local endpoint and transport match.</returns>
    public bool Matches(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var connection = context.Connection;

        // The socket endpoint is independent of request metadata rewritten by forwarding middleware.
        return connection.LocalIpAddress is { } local
            && connection.LocalPort == Port
            && NormalizeAddress(local).Equals(NormalizeAddress(Address))
            && (Cleartext
                ? context.Features.Get<IConnectionSocketFeature>()?.Socket.RemoteEndPoint is IPEndPoint peer
                    && IsLoopback(NormalizeAddress(peer.Address))
                : context.Features.Get<ITlsHandshakeFeature>() is not null);
    }

    private static bool IsLoopback(IPAddress address) =>
        address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback);

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
