using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Owns the generation-scoped HTTP handler and the TLS trust material bound to that generation.</summary>
internal sealed class ApiCatalogueTransport : IDisposable
{
    private X509Certificate2Collection? _roots;
    private X509Certificate2? _clientCertificate;
    private HttpClient? _client;
    private SocketsHttpHandler? _handler;

    /// <summary>Initializes a new instance of the <see cref="ApiCatalogueTransport"/> class.</summary>
    /// <param name="trust">The active trust policy; its material is loaded into this generation only.</param>
    public ApiCatalogueTransport(ApiCatalogueTrustPolicy trust)
    {
        ArgumentNullException.ThrowIfNull(trust);
        try
        {
            _roots = trust.LoadRootCertificates();
            _clientCertificate = trust.LoadClientCertificate();
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = ApiCatalogueContracts.FetchTimeout,
                MaxConnectionsPerServer = 2,
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                UseCookies = false,
                UseProxy = false,
            };
            if (_roots is not null)
            {
                handler.SslOptions.RemoteCertificateValidationCallback =
                    (_, certificate, chain, errors) => ValidateServerCertificate(certificate, chain, errors);
            }

            if (_clientCertificate is not null)
            {
                handler.SslOptions.ClientCertificates = [_clientCertificate];
            }

            _handler = handler;
            _client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Gets the live client; never used after this transport is retired.</summary>
    /// <exception cref="ObjectDisposedException">The transport has already been retired.</exception>
    internal HttpClient Client => _client ?? throw new ObjectDisposedException(nameof(ApiCatalogueTransport));

    /// <inheritdoc/>
    public void Dispose()
    {
        _client?.Dispose();
        _handler?.Dispose();
        _clientCertificate?.Dispose();
        ApiCatalogueTrustPolicy.DisposeCertificates(_roots);
        _clientCertificate = null;
        _roots = null;
        _client = null;
        _handler = null;
    }

    private bool ValidateServerCertificate(
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors)
    {
        var roots = _roots;
        if (roots is null || certificate is null)
        {
            return false;
        }

        if ((errors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch))
            != SslPolicyErrors.None)
        {
            return false;
        }

        try
        {
            using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            using var customChain = new X509Chain();
            var policy = customChain.ChainPolicy;
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.AddRange(roots);
            policy.RevocationMode = X509RevocationMode.NoCheck;
            policy.VerificationFlags = X509VerificationFlags.NoFlag;
            policy.DisableCertificateDownloads = true;
            if (chain is not null)
            {
                foreach (var element in chain.ChainElements)
                {
                    _ = policy.ExtraStore.Add(element.Certificate);
                }
            }

            return customChain.Build(leaf);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
