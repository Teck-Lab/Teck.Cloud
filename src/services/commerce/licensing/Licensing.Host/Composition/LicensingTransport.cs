using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SharedKernel.Infrastructure.Auth;
using SharedKernel.Infrastructure.Hosting;

namespace Teck.Cloud.Commerce.Licensing.Host.Composition;

internal static class LicensingTransport
{
    internal static IdentityTransport ReadCommerceTransport(ConfigurationManager configuration, IHostEnvironment environment)
    {
        var value = configuration["Commerce:ServiceTransport"] ?? configuration["Commerce:Transport"];
        var transport = string.IsNullOrWhiteSpace(value)
            ? IdentityTransport.Https
            : RequiredCommerceTransport(value);
        Require(
            transport != IdentityTransport.IsolatedDevelopment || IsTestingOrDevelopment(environment.EnvironmentName),
            "Commerce:ServiceTransport may select IsolatedDevelopment only in Testing or Development.");
        return transport;
    }

    internal static ServiceListener? ReadGrpcListener(
        ConfigurationManager configuration,
        IdentityTransport transport,
        IHostEnvironment environment)
    {
        var cleartextHttp2 = configuration.GetValue("CommerceLicensing:Grpc:CleartextHttp2", defaultValue: false);
        var value = configuration["CommerceLicensing:Grpc:ListenUrl"];
        if (string.IsNullOrWhiteSpace(value))
        {
            return cleartextHttp2
                ? throw new InvalidOperationException(
                    "CommerceLicensing:Grpc:CleartextHttp2 requires an explicitly configured loopback ListenUrl.")
                : null;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
            || url.UserInfo.Length != 0
            || url.Query.Length != 0
            || url.Fragment.Length != 0
            || !IsRootPath(url.AbsolutePath)
            || url.IsDefaultPort
            || url.Port == 0
            || (!string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                && !string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "CommerceLicensing:Grpc:ListenUrl must be an absolute HTTP(S) URL with an explicit port"
                + " and no user information, query or fragment.");
        }

        var cleartext = string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal);
        if (cleartext != cleartextHttp2)
        {
            throw new InvalidOperationException(
                "CommerceLicensing:Grpc:CleartextHttp2 must match the configured ListenUrl scheme.");
        }

        if (!IPAddress.TryParse(url.Host, out var address)
            || NormalizeAddress(address).Equals(IPAddress.Any)
            || address.Equals(IPAddress.IPv6Any))
        {
            throw new InvalidOperationException(
                "CommerceLicensing:Grpc:ListenUrl must bind a specific IP address, not a DNS name or wildcard.");
        }

        var httpPrefix = Uri.UriSchemeHttp + Uri.SchemeDelimiter;
        Require(
            !cleartext
                || (transport == IdentityTransport.IsolatedDevelopment
                    && IsTestingOrDevelopment(environment.EnvironmentName)
                    && (value.StartsWith(httpPrefix + "127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                        || value.StartsWith(httpPrefix + "[::1]:", StringComparison.OrdinalIgnoreCase))),
            "A cleartext Licensing gRPC listener is permitted only on literal 127.0.0.1 or ::1 under IsolatedDevelopment in Testing or Development.");
        return new ServiceListener(address, url.Port, cleartext);
    }

    internal static void ValidateFallbackListeners(
        ConfigurationManager configuration,
        IdentityTransport transport,
        IHostEnvironment environment,
        ServiceListener? listener)
    {
        if (listener is not null)
        {
            return;
        }

        var urls = configuration["urls"];
        if (string.IsNullOrWhiteSpace(urls))
        {
            return;
        }

        foreach (var value in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
                || url.UserInfo.Length != 0
                || url.Query.Length != 0
                || url.Fragment.Length != 0
                || !string.Equals(url.AbsolutePath, "/", StringComparison.Ordinal)
                || (!string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                    && !string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    "Licensing listeners must be absolute HTTP(S) origins without path, query, fragment or user information.");
            }

            if (string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
            {
                continue;
            }

            if (transport != IdentityTransport.IsolatedDevelopment
                || !IsTestingOrDevelopment(environment.EnvironmentName)
                || url.IsDefaultPort
                || !IPAddress.TryParse(url.Host.Trim('[', ']'), out var address)
                || !IPAddress.IsLoopback(address))
            {
                throw new InvalidOperationException(
                    "A cleartext Licensing listener is permitted only as a literal 127.0.0.1 or ::1 URL"
                    + " with an explicit port under IsolatedDevelopment in Testing or Development.");
            }
        }
    }

    internal static Uri ParseOrdersAddress(string value, IdentityTransport transport, IHostEnvironment environment)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var address)
            || address.UserInfo.Length != 0
            || address.Query.Length != 0
            || address.Fragment.Length != 0
            || (!string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                && !string.Equals(address.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "CommerceOrders:GrpcAddress must be an absolute HTTP(S) URI without user information, query or fragment.");
        }

        var https = string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);
        var isolatedLoopback = transport == IdentityTransport.IsolatedDevelopment
            && IsTestingOrDevelopment(environment.EnvironmentName)
            && !address.IsDefaultPort
            && IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip)
            && IPAddress.IsLoopback(ip);
        return https || isolatedLoopback
            ? address
            : throw new InvalidOperationException(
                "CommerceOrders:GrpcAddress must use HTTPS, or cleartext only as a literal loopback"
                + " address with an explicit port under IsolatedDevelopment in Testing or Development.");
    }

    internal static void ConfigureTransport(WebApplicationBuilder builder, ServiceListener? listener)
    {
        var kestrel = builder.Configuration.GetSection("Kestrel");
        if (listener is not null
            && (kestrel.GetSection("Endpoints").GetChildren().Any()
                || builder.Configuration.GetValue<bool>(WebHostDefaults.PreferHostingUrlsKey)))
        {
            throw new InvalidOperationException(
                "CommerceLicensing:Grpc:ListenUrl cannot be combined with Kestrel endpoints or preferred hosting URLs.");
        }

        _ = builder.WebHost.ConfigureKestrel(options =>
        {
            if (listener is not null)
            {
                _ = options.Configure(kestrel, reloadOnChange: false);
                options.Listen(listener.Address, listener.Port, endpoint =>
                {
                    endpoint.Protocols = listener.Cleartext ? HttpProtocols.Http2 : HttpProtocols.Http1AndHttp2;
                    if (!listener.Cleartext)
                    {
                        _ = endpoint.UseHttps();
                    }
                });
                return;
            }

            options.ConfigureEndpointDefaults(endpoint => endpoint.Protocols = HttpProtocols.Http1AndHttp2);
        });
    }

    private static IdentityTransport RequiredCommerceTransport(string value) =>
        Enum.TryParse<IdentityTransport>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new InvalidOperationException("Commerce:ServiceTransport must be Https, AmbientMesh or IsolatedDevelopment.");

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private static bool IsRootPath(string path) =>
        path.Length == 0 || string.Equals(path, "/", StringComparison.Ordinal);

    private static bool IsTestingOrDevelopment(string environmentName) =>
        string.Equals(environmentName, "Testing", StringComparison.OrdinalIgnoreCase)
        || string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);
}
