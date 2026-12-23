using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Teck.Cloud.Commerce.Contracts;

namespace CustomerGateway.IntegrationTests;

/// <summary>Local signing fixture for isolated ingress claim and delegated signature controls.</summary>
internal sealed class CustomerEdgeIdentity : IAsyncDisposable
{
    private const string Realm = "edge-signature-test";
    private const string KeyId = "edge-trusted-key";
    private const string Subject = "edge-customer-subject";
    private const string Alias = "edge-tenant";
    private const string RealmPath = "/realms/" + Realm;
    private const string TokenPath = RealmPath + "/protocol/openid-connect/token";
    private const string KeysPath = RealmPath + "/protocol/openid-connect/certs";
    private static readonly JsonWebTokenHandler Tokens = new();
    private static readonly string[] ResponseTypes = ["code"];
    private static readonly string[] SubjectTypes = ["public"];
    private static readonly string[] SigningAlgorithms = [SecurityAlgorithms.RsaSha256];
    private readonly WebApplication _application;
    private readonly RSA _trustedKey = RSA.Create(2048);
    private readonly RSA _untrustedKey = RSA.Create(2048);
    private Uri _address = null!;

    private CustomerEdgeIdentity(WebApplication application, bool validDelegatedSignature)
    {
        _application = application;
        _ = application.MapGet(RealmPath + "/.well-known/openid-configuration", Metadata);
        _ = application.MapGet(KeysPath, Keys);
        _ = application.MapPost(TokenPath, () => Results.Json(new
        {
            access_token = CreateToken(CommerceAuth.OrdersHttpAudience, CommerceAuth.CustomerEdgeClientId, CommerceAuth.OrdersHttpAudience, validDelegatedSignature),
            token_type = "Bearer",
            expires_in = 300,
        }));
    }

    internal Guid TenantId { get; } = Guid.NewGuid();

    private Uri Issuer => new(_address, RealmPath);

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        using (_trustedKey)
        using (_untrustedKey)
        using (var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            await CommerceFixtureCleanup.StopAndDisposeAsync(_application, shutdown.Token).ConfigureAwait(false);
        }
    }

    internal static async Task<CustomerEdgeIdentity> StartAsync(CancellationToken cancellationToken, bool validDelegatedSignature = true)
    {
        var builder = WebApplication.CreateBuilder();
        _ = builder.Logging.ClearProviders();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        var application = builder.Build();
        var identity = new CustomerEdgeIdentity(application, validDelegatedSignature);
        try
        {
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(TimeSpan.FromSeconds(15));
            await application.StartAsync(startup.Token).ConfigureAwait(false);
            identity._address = BoundLoopback.Read(application, Uri.UriSchemeHttp);
            return identity;
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, identity).ConfigureAwait(false);
            throw;
        }
    }

    internal string[] Settings(Uri ordersAddress) =>
    [
        "--environment=Testing",
        "--urls=https://127.0.0.1:0",
        "--Commerce:Orders:HttpAddress=" + ordersAddress,
        "--Commerce:Transport=IsolatedDevelopment",
        "--Commerce:Identity:ServerUrl=" + _address,
        "--Commerce:Identity:Realm=" + Realm,
        "--Commerce:Identity:PublicIssuer=" + Issuer,
        "--Commerce:Identity:TokenEndpoint=" + new Uri(_address, TokenPath),
        "--Commerce:Identity:Transport=IsolatedDevelopment",
        "--Commerce:Identity:ClientId=" + CommerceAuth.CustomerEdgeClientId,
        "--Commerce:Identity:ClientSecret=" + RandomNumberGenerator.GetHexString(48),
    ];

    internal string IngressToken(string audience = CommerceAuth.CommerceCustomerGatewayAudience, string authorizedParty = "storefront") =>
        CreateToken(audience, authorizedParty, CommerceAuth.CommerceCustomerGatewayAudience, trustedSignature: true);

    private IResult Metadata() => Results.Json(new
    {
        issuer = Issuer.AbsoluteUri,
        jwks_uri = new Uri(_address, KeysPath).AbsoluteUri,
        token_endpoint = new Uri(_address, TokenPath).AbsoluteUri,
        authorization_endpoint = new Uri(_address, RealmPath + "/protocol/openid-connect/auth").AbsoluteUri,
        response_types_supported = ResponseTypes,
        subject_types_supported = SubjectTypes,
        id_token_signing_alg_values_supported = SigningAlgorithms,
    });

    private IResult Keys()
    {
        var key = _trustedKey.ExportParameters(includePrivateParameters: false);
        return Results.Json(new
        {
            keys = new[]
            {
                new
                {
                    kty = "RSA",
                    kid = KeyId,
                    use = "sig",
                    alg = SecurityAlgorithms.RsaSha256,
                    n = Base64UrlEncoder.Encode(key.Modulus),
                    e = Base64UrlEncoder.Encode(key.Exponent),
                },
            },
        });
    }

    private string CreateToken(string audience, string authorizedParty, string roleAudience, bool trustedSignature) => Tokens.CreateToken(new SecurityTokenDescriptor
    {
        Issuer = Issuer.AbsoluteUri,
        Audience = audience,
        Expires = DateTime.UtcNow.AddMinutes(5),
        NotBefore = DateTime.UtcNow.AddMinutes(-1),
        IssuedAt = DateTime.UtcNow,
        TokenType = "Bearer",
        SigningCredentials = new SigningCredentials(new RsaSecurityKey(trustedSignature ? _trustedKey : _untrustedKey) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256),
        Claims = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["sub"] = Subject,
            ["azp"] = authorizedParty,
            ["organization"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [Alias] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["id"] = TenantId.ToString("D"),
                },
            },
            ["resource_access"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [roleAudience] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["roles"] = new[] { CommerceAuth.CustomerPermission },
                },
            },
        },
    });
}
