using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;

namespace Commerce.TestSupport;

internal static class CommerceEdgeTls
{
    /// <summary>A fixture-only TLS name for forwarding tests that override the HTTP Host header.</summary>
    internal const string AlternateHost = "commerce-edge.invalid";

    /// <summary>A named loopback HTTPS origin for listener tests.</summary>
    internal const string LoopbackHost = "commerce-edge.localhost";

    private static readonly Lazy<X509Certificate2> Certificate = new(CreateCertificate);

    internal static void Configure(WebApplicationBuilder builder) =>
        _ = builder.WebHost.ConfigureKestrel(options =>
            options.ConfigureHttpsDefaults(https => https.ServerCertificate = Certificate.Value));

    internal static SocketsHttpHandler CreateHandler()
    {
        var trust = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };
        _ = trust.CustomTrustStore.Add(Certificate.Value);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = trust },
        };
    }

    internal static X509Certificate2 ForServer(X509Certificate2 certificate)
    {
        // Schannel needs a key container for server credentials on Windows.
        if (!OperatingSystem.IsWindows())
        {
            return certificate;
        }

        using (certificate)
        {
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), password: null);
        }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Commerce integration edge", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName(AlternateHost);
        names.AddDnsName(LoopbackHost);
        request.CertificateExtensions.Add(names.Build());
        return ForServer(request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1)));
    }
}
