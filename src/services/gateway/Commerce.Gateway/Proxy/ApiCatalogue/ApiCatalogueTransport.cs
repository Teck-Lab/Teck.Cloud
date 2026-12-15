using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Teck.Cloud.Commerce.Gateway.Proxy.ApiCatalogue;

/// <summary>Owns the generation-scoped HTTP handler and the TLS trust material bound to that generation.</summary>
internal sealed class ApiCatalogueTransport : IDisposable
{
    private static readonly Oid ServerAuthenticationOid = new("1.3.6.1.5.5.7.3.1");

    private readonly Lock _gate = new();
    private X509Certificate2Collection? _roots;
    private X509Certificate2? _clientCertificate;
    private HttpClient? _client;
    private SocketsHttpHandler? _handler;
    private int _leases;
    private bool _retired;
    private bool _disposed;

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

    /// <summary>Gets the live client; never used after every lease has returned from a retired transport.</summary>
    /// <exception cref="ObjectDisposedException">The transport has already been retired and drained.</exception>
    internal HttpClient Client => _client ?? throw new ObjectDisposedException(nameof(ApiCatalogueTransport));

    /// <inheritdoc/>
    public void Dispose() => Retire();

    /// <summary>Rents this transport for one in-flight refresh; a retired transport is never handed out.</summary>
    /// <returns>True only while this transport still belongs to the active generation.</returns>
    internal bool TryRent()
    {
        lock (_gate)
        {
            if (_retired || _disposed)
            {
                return false;
            }

            _leases++;
            return true;
        }
    }

    /// <summary>Returns one refresh lease; the last lease on a retired transport disposes its connections.</summary>
    internal void Return()
    {
        var dispose = false;
        lock (_gate)
        {
            if (_leases == 0)
            {
                return;
            }

            _leases--;
            if (_leases == 0 && _retired && !_disposed)
            {
                _disposed = true;
                dispose = true;
            }
        }

        if (dispose)
        {
            DisposeCore();
        }
    }

    /// <summary>Stops handing out this transport and disposes it once every rented refresh has returned.</summary>
    internal void Retire()
    {
        var dispose = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _retired = true;
            if (_leases == 0)
            {
                _disposed = true;
                dispose = true;
            }
        }

        if (dispose)
        {
            DisposeCore();
        }
    }

    private void DisposeCore()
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
            _ = policy.ApplicationPolicy.Add(ServerAuthenticationOid);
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
