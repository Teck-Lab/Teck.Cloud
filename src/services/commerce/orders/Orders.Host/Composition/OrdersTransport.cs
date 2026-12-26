using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SharedKernel.Infrastructure.Auth;
using SharedKernel.Infrastructure.Hosting;

namespace Teck.Cloud.Commerce.Orders.Host.Composition;

internal static class OrdersTransport
{
    internal static (OrdersIdentityOptions Identity, Uri ServerUrl, IdentityTransport Transport) ReadIdentity(
        IConfigurationSection section,
        IHostEnvironment environment)
    {
        var identity = section.GetSection("Identity").Get<OrdersIdentityOptions>()
            ?? throw new InvalidOperationException("CommerceOrders:Identity is required.");
        var transport = Enum.TryParse<IdentityTransport>(identity.Transport, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new InvalidOperationException("CommerceOrders:Identity:Transport must be Https, AmbientMesh or IsolatedDevelopment.");
        var serverUrl = ParseDestination(identity.ServerUrl, "CommerceOrders:Identity:ServerUrl", transport, environment, allowAmbientCleartext: true);
        _ = ParseOptionalDestination(identity.PublicIssuer, "CommerceOrders:Identity:PublicIssuer", transport, environment, allowAmbientCleartext: true);
        _ = ParseOptionalDestination(identity.CustomerIssuer, "CommerceOrders:Identity:CustomerIssuer", transport, environment, allowAmbientCleartext: true);
        _ = ParseOptionalDestination(identity.AdminServerUrl, "CommerceOrders:Identity:AdminServerUrl", transport, environment, allowAmbientCleartext: true);
        _ = ParseOptionalDestination(identity.AdminIssuer, "CommerceOrders:Identity:AdminIssuer", transport, environment, allowAmbientCleartext: true);
        return !string.IsNullOrWhiteSpace(identity.Realm) && !string.IsNullOrWhiteSpace(identity.TenantReaderClientSecret)
            ? (identity, serverUrl, transport)
            : throw new InvalidOperationException("CommerceOrders:Identity requires ServerUrl, Realm and TenantReaderClientSecret.");
    }

    internal static IdentityTransport ReadCommerceTransport(ConfigurationManager configuration, IHostEnvironment environment) =>
        configuration["Commerce:ServiceTransport"] switch
        {
            null => IdentityTransport.Https,
            var value when string.Equals(value, "Https", StringComparison.OrdinalIgnoreCase) => IdentityTransport.Https,
            var value when string.Equals(value, "IsolatedDevelopment", StringComparison.OrdinalIgnoreCase)
                && IsTestingOrDevelopment(environment.EnvironmentName) => IdentityTransport.IsolatedDevelopment,
            _ => throw new InvalidOperationException("Commerce:ServiceTransport must be Https, or IsolatedDevelopment in Testing or Development."),
        };

    internal static (ServiceListener Http, ServiceListener Grpc) ConfigureListeners(
        WebApplicationBuilder builder,
        IConfigurationSection section,
        IdentityTransport transport)
    {
        var listen = section.GetSection("Listen").Get<OrdersListenOptions>() ?? new OrdersListenOptions();
        var grpc = ParseListen(listen.GrpcUrl, "CommerceOrders:Listen:GrpcUrl", transport, builder.Environment);
        var http = ParseListen(listen.HttpUrl, "CommerceOrders:Listen:HttpUrl", transport, builder.Environment);
        if (grpc.Port == http.Port)
        {
            throw new InvalidOperationException("gRPC and HTTP endpoints require distinct ports.");
        }

        _ = builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(grpc.Address, grpc.Port, endpoint =>
            {
                endpoint.Protocols = HttpProtocols.Http2;
                if (!grpc.Cleartext)
                {
                    _ = endpoint.UseHttps();
                }
            });
            options.Listen(http.Address, http.Port, endpoint =>
            {
                endpoint.Protocols = HttpProtocols.Http1;
                if (!http.Cleartext)
                {
                    _ = endpoint.UseHttps();
                }
            });
        });

        return (http, grpc);
    }

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static ServiceListener ParseListen(
        string value,
        string key,
        IdentityTransport transport,
        IHostEnvironment environment)
    {
        var uri = ParseProtectedUri(value, key);
        var cleartext = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal);
        if (!cleartext && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(key + " must be an absolute HTTP or HTTPS URL.");
        }

        if (cleartext)
        {
            RequireIsolatedLoopback(uri, key, transport, environment);
            var httpPrefix = Uri.UriSchemeHttp + Uri.SchemeDelimiter;
            if (!uri.OriginalString.StartsWith(httpPrefix + "127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                && !uri.OriginalString.StartsWith(httpPrefix + "[::1]:", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(key + " must bind 127.0.0.1 or ::1 for isolated Commerce cleartext.");
            }
        }

        return uri.Port != 0
            && IPAddress.TryParse(uri.Host, out var address)
            && !NormalizeAddress(address).Equals(IPAddress.Any)
            && !address.Equals(IPAddress.IPv6Any)
                ? new ServiceListener(address, uri.Port, cleartext)
                : throw new InvalidOperationException(key + " must bind a specific IP address on a nonzero port, never a DNS name or wildcard.");
    }

    private static Uri ParseDestination(
        string value,
        string key,
        IdentityTransport transport,
        IHostEnvironment environment,
        bool allowAmbientCleartext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var uri = ParseProtectedUri(value, key);
        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            return uri;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(key + " must be an absolute HTTP or HTTPS URL.");
        }

        if (allowAmbientCleartext && transport == IdentityTransport.AmbientMesh)
        {
            return uri;
        }

        RequireIsolatedLoopback(uri, key, transport, environment);
        return uri;
    }

    private static Uri? ParseOptionalDestination(
        string? value,
        string key,
        IdentityTransport transport,
        IHostEnvironment environment,
        bool allowAmbientCleartext) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : ParseDestination(value, key, transport, environment, allowAmbientCleartext);

    private static void RequireIsolatedLoopback(
        Uri uri,
        string key,
        IdentityTransport transport,
        IHostEnvironment environment)
    {
        if (!transport.Equals(IdentityTransport.IsolatedDevelopment)
            || !IsTestingOrDevelopment(environment.EnvironmentName)
            || uri.IsDefaultPort
            || !IPAddress.TryParse(uri.Host, out var address)
            || !IPAddress.IsLoopback(address))
        {
            throw new InvalidOperationException(
                key + " may use cleartext HTTP only as a literal loopback address on an explicit port under IsolatedDevelopment in Testing or Development.");
        }
    }

    private static Uri ParseProtectedUri(string value, string key) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.UserInfo.Length == 0
        && uri.Query.Length == 0
        && uri.Fragment.Length == 0
            ? uri
            : throw new InvalidOperationException(key + " must be an absolute URI without user info, query or fragment.");

    private static bool IsTestingOrDevelopment(string environmentName) =>
        string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase)
        || string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);
}
