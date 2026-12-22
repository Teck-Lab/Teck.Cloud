using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using Commerce.IntegrationTests.Gateway;
using Commerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Auth;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.CustomerGateway.Host;
using Teck.Cloud.Commerce.Gateway.Proxy;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Focused proof that edges validate issuer-bound audiences and delegated token signatures.</summary>
public sealed class CommerceEdgeAuthenticationTests
{
    private const string CustomerWebClient = "storefront";
    private const string AdminWebClient = "admin";
    private static readonly string OrderAKey = CommerceFixtures.OrderA.ToString("D");
    private static readonly string[] ProtectedAudiences =
    [
        CommerceAuth.CustomerGatewayAudience,
        CommerceAuth.AdminGatewayAudience,
        CommerceAuth.CommerceCustomerGatewayAudience,
        CommerceAuth.CommerceAdminGatewayAudience,
        CommerceAuth.OrdersHttpAudience,
        CommerceAuth.OrdersGrpcAudience,
        CommerceAuth.LicensingGrpcAudience,
    ];

    /// <summary>An exchanged token must not carry a second protected Commerce audience.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task IssuerBoundSchemesRejectAdditionalProtectedAudiences()
    {
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddCommerceOrdersServiceAuthV2(OrdersAuthOptions());
        await using var provider = services.BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();

        await AssertAudienceProfileAsync(
            monitor.Get(CommerceAuth.CommerceCustomerHttpAuthenticationScheme),
            CommerceAuth.OrdersHttpAudience).ConfigureAwait(true);
        await AssertAudienceProfileAsync(
            monitor.Get(CommerceAuth.CommerceAdminHttpAuthenticationScheme),
            CommerceAuth.OrdersHttpAudience).ConfigureAwait(true);
        await AssertAudienceProfileAsync(
            monitor.Get(CommerceAuth.OrdersGrpcAuthenticationScheme),
            CommerceAuth.OrdersGrpcAudience).ConfigureAwait(true);
    }

    /// <summary>A delegated response signed by a key the configured realm never published is rejected before any forward.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task InvalidSignatureDelegatedTokenIsRejectedBeforeForwarding()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var identity = await FakeIdentityProvider.StartAsync(cancellation).ConfigureAwait(true);
        identity.UseInvalidDelegatedSignature();
        var script = new FakeCommerceScript()
            .Order(OrderAKey, CustomerOrderReply.Ok(ActiveOrder()))
            .License(OrderAKey, CommerceFixtures.InitialDesiredRevision, LicenseReply.Ok(CommerceFixtures.Envelope()));
        await using var backend = await FakeCommerceBackend.StartAsync(script, cancellation).ConfigureAwait(true);
        await using var gateway = await GatewayProcess.StartAsync(backend, identity, cancellation).ConfigureAwait(true);

        using var response = await SendOrderAsync(gateway, identity, cancellation).ConfigureAwait(true);

        response.Status.ShouldBe(HttpStatusCode.Forbidden);
        response.Root.GetProperty("code").GetString().ShouldBe(CommerceErrorCodes.Forbidden);
        backend.Recorder.Calls.ShouldBeEmpty();
    }

    /// <summary>Gateway ingress rejects a non-web authorized party.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task EdgeIngressRejectsWrongAuthorizedParty()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var identity = await FakeIdentityProvider.StartAsync(cancellation).ConfigureAwait(true);
        var script = new FakeCommerceScript()
            .Order(OrderAKey, CustomerOrderReply.Ok(ActiveOrder()))
            .License(OrderAKey, CommerceFixtures.InitialDesiredRevision, LicenseReply.Ok(CommerceFixtures.Envelope()));
        await using var backend = await FakeCommerceBackend.StartAsync(script, cancellation).ConfigureAwait(true);
        await using var gateway = await GatewayProcess.StartAsync(backend, identity, cancellation).ConfigureAwait(true);
        var wrongParty = identity.CreateIngressToken(AdminWebClient);

        using var response = await SendOrderAsync(gateway, wrongParty, cancellation).ConfigureAwait(true);
        response.Status.ShouldBe(HttpStatusCode.Unauthorized);
        response.Root.GetProperty("code").GetString().ShouldBe(CommerceErrorCodes.Unauthenticated);

        backend.Recorder.Calls.ShouldBeEmpty();
    }

    /// <summary>The admin exchange uses the same issuer-bound validator and rejects an invalid signature.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task AdminExchangeRejectsInvalidSignature()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var identity = await FakeIdentityProvider.StartAsync(cancellation).ConfigureAwait(true);
        identity.UseInvalidDelegatedSignature(CommerceAuth.AdminEdgeClientId);
        var options = AdminAuthOptions(identity);
        var services = new ServiceCollection();
        _ = services.AddLogging();
        _ = services.AddCommerceAdminGatewayAuth(options);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Headers.Authorization = "Bearer " + identity.IngressToken;
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", FakeIdentityProvider.SubjectValue),
                new Claim("iss", identity.Issuer.AbsoluteUri.TrimEnd('/')),
            ],
            "edge-test"));
        var exchange = new AdminOrdersHttpTokenExchange(
            scope.ServiceProvider.GetRequiredService<OAuthTokenClient>(),
            options,
            scope.ServiceProvider.GetRequiredService<ILogger<AdminOrdersHttpTokenExchange>>());

        var result = await exchange.ExchangeAsync(context, cancellation).ConfigureAwait(true);

        result.Problem.ShouldNotBeNull().Code.ShouldBe(CommerceErrorCodes.Forbidden);
    }

    /// <summary>The positive control proves the same fixture and metadata path accept a correctly signed delegated token.</summary>
    /// <returns>The verification task.</returns>
    [Fact]
    public async Task ValidSignatureDelegatedTokenIsForwarded()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var identity = await FakeIdentityProvider.StartAsync(cancellation).ConfigureAwait(true);
        identity.UseValidDelegatedSignature();
        var script = new FakeCommerceScript()
            .Order(OrderAKey, CustomerOrderReply.Ok(ActiveOrder()))
            .License(OrderAKey, CommerceFixtures.InitialDesiredRevision, LicenseReply.Ok(CommerceFixtures.Envelope()));
        await using var backend = await FakeCommerceBackend.StartAsync(script, cancellation).ConfigureAwait(true);
        await using var gateway = await GatewayProcess.StartAsync(backend, identity, cancellation).ConfigureAwait(true);

        using var response = await SendOrderAsync(gateway, identity, cancellation).ConfigureAwait(true);

        response.Status.ShouldBe(HttpStatusCode.OK);
        backend.Recorder.Count("GetCustomerOrder", CommerceFixtures.OrderA).ShouldBe(1);
    }

    private static CommerceAuthOptions AdminAuthOptions(FakeIdentityProvider identity) => new()
    {
        ServerUrl = identity.BaseUrl,
        Realm = "edge-test",
        PublicIssuer = identity.Issuer,
        Transport = IdentityTransport.IsolatedDevelopment,
        TokenEndpoint = identity.TokenEndpoint,
        ClientId = CommerceAuth.AdminEdgeClientId,
        ClientSecret = "edge-test-secret",
    };

    private static CommerceAuthOptions OrdersAuthOptions() => new()
    {
        ServerUrl = new Uri("https://identity.edge.test"),
        Realm = "commerce-admin",
        PublicIssuer = new Uri("https://identity.edge.test/realms/commerce-admin"),
        Transport = IdentityTransport.Https,
        CustomerServerUrl = new Uri("https://identity.edge.test"),
        CustomerRealm = "commerce-customer",
        CustomerIssuer = new Uri("https://identity.edge.test/realms/commerce-customer"),
        AdminServerUrl = new Uri("https://identity.edge.test"),
        AdminRealm = "commerce-admin",
        AdminIssuer = new Uri("https://identity.edge.test/realms/commerce-admin"),
    };

    private static async Task AssertAudienceProfileAsync(JwtBearerOptions options, string expectedAudience)
    {
        (await ValidatesAsync(options, [expectedAudience]).ConfigureAwait(true)).ShouldBeTrue();
        (await ValidatesAsync(options, [expectedAudience, "account"]).ConfigureAwait(true)).ShouldBeTrue();
        foreach (var protectedAudience in ProtectedAudiences)
        {
            if (!string.Equals(protectedAudience, expectedAudience, StringComparison.Ordinal))
            {
                (await ValidatesAsync(options, [expectedAudience, protectedAudience]).ConfigureAwait(true)).ShouldBeFalse();
            }
        }

        (await ValidatesAsync(options, ["account"]).ConfigureAwait(true)).ShouldBeFalse();
    }

    private static async Task<bool> ValidatesAsync(JwtBearerOptions options, string[] audiences)
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "audience-profile-test" };
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = options.TokenValidationParameters.ValidIssuer
                ?? throw new InvalidOperationException("The issuer-bound scheme has no exact issuer."),
            Expires = DateTime.UtcNow.AddMinutes(5),
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            IssuedAt = DateTime.UtcNow,
            TokenType = "Bearer",
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["sub"] = "audience-profile-subject",
                ["azp"] = CommerceAuth.CustomerEdgeClientId,
            },
        };
        foreach (var audience in audiences)
        {
            descriptor.Audiences.Add(audience);
        }

        var parameters = options.TokenValidationParameters.Clone();
        parameters.IssuerSigningKeys = [key];
        parameters.ValidateIssuerSigningKey = true;
        var handler = new JsonWebTokenHandler();
        var result = await handler.ValidateTokenAsync(handler.CreateToken(descriptor), parameters).ConfigureAwait(true);
        return result.IsValid;
    }

    private static Task<CommerceHttpResponse> SendOrderAsync(
        GatewayProcess gateway,
        FakeIdentityProvider identity,
        CancellationToken cancellationToken) =>
        SendOrderAsync(gateway, identity.IngressToken, cancellationToken);

    private static async Task<CommerceHttpResponse> SendOrderAsync(
        GatewayProcess gateway,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/commerce/orders/" + OrderAKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await gateway.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return await CommerceHttpResponse.ReadAsync(response, cancellationToken).ConfigureAwait(false);
    }

    private static CustomerOrderFixture ActiveOrder() =>
        CommerceFixtures.ActiveOrder(CommerceFixtures.OrderA, CommerceFixtures.SubscriptionA, CommerceFixtures.AUpdatedAt);

    private sealed class FakeIdentityProvider : IAsyncDisposable
    {
        private const string RealmName = "edge-test";
        private const string TrustedKeyId = "edge-trusted-key";
        private const string TenantAlias = "edge-tenant";
        private const string Subject = "edge-customer-subject";
        private static readonly JsonWebTokenHandler TokenHandler = new();
        private static readonly Guid TenantId = new(0x51515151, 0x5252, 0x4333, 0x84, 0x44, 0x55, 0x55, 0x66, 0x66, 0x77, 0x77);
        private static readonly string[] CodeResponseTypes = ["code"];
        private static readonly string[] PublicSubjectTypes = ["public"];
        private static readonly string[] RsaSigningAlgorithms = ["RS256"];
        private readonly RSA _trustedKey = RSA.Create(2048);
        private readonly RSA _attackerKey = RSA.Create(2048);
        private WebApplication? _application;
        private string _delegatedToken = string.Empty;

        private FakeIdentityProvider(WebApplication application)
        {
            _application = application;
        }

        internal static string TenantIdValue => TenantId.ToString("D");

        internal static string SubjectValue => Subject;

        internal Uri BaseUrl { get; private set; } = null!;

        internal string IngressToken { get; private set; } = string.Empty;

        internal Uri Issuer => new(RealmBase());

        internal Uri TokenEndpoint => new(RealmBase() + "/protocol/openid-connect/token");

        public async ValueTask DisposeAsync()
        {
            var application = _application;
            if (application is not null)
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await application.StopAsync(shutdown.Token).ConfigureAwait(false);
                await application.DisposeAsync().ConfigureAwait(false);
                _application = null;
            }

            _trustedKey.Dispose();
            _attackerKey.Dispose();
        }

        internal static async Task<FakeIdentityProvider> StartAsync(CancellationToken cancellationToken)
        {
            var builder = WebApplication.CreateBuilder();
            _ = builder.Logging.ClearProviders();
            _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
            var application = builder.Build();
            var identity = new FakeIdentityProvider(application);
            _ = application.MapGet("/realms/" + RealmName + "/.well-known/openid-configuration", identity.MetadataDocument);
            _ = application.MapGet("/realms/" + RealmName + "/protocol/openid-connect/certs", identity.Jwks);
            _ = application.MapPost("/realms/" + RealmName + "/protocol/openid-connect/token", identity.TokenResponse);
            try
            {
                await application.StartAsync(cancellationToken).ConfigureAwait(false);
                identity.BaseUrl = new Uri(application.Urls.Single());
                identity.IngressToken = identity.CreateIngressToken(CustomerWebClient);
                identity.UseValidDelegatedSignature();
                return identity;
            }
            catch
            {
                await identity.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        internal void UseInvalidDelegatedSignature() => UseInvalidDelegatedSignature(CommerceAuth.CustomerEdgeClientId);

        internal void UseInvalidDelegatedSignature(string authorizedParty) =>
            _delegatedToken = CreateDelegatedToken(_attackerKey, authorizedParty);

        internal void UseValidDelegatedSignature() => _delegatedToken = CreateDelegatedToken(_trustedKey);

        internal string CreateIngressToken(string authorizedParty, params string[] additionalAudiences)
        {
            var audiences = new string[additionalAudiences.Length + 1];
            audiences[0] = CommerceAuth.CommerceCustomerGatewayAudience;
            additionalAudiences.CopyTo(audiences, 1);
            return CreateToken(
                _trustedKey,
                audiences,
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["sub"] = Subject,
                    ["azp"] = authorizedParty,
                    ["organization"] = OrganizationClaim(),
                    ["resource_access"] = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        [CommerceAuth.CommerceCustomerGatewayAudience] = new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            ["roles"] = new[] { CommerceAuth.CustomerPermission },
                        },
                    },
                });
        }

        private static Dictionary<string, object> OrganizationClaim() => new(StringComparer.Ordinal)
        {
            [TenantAlias] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["id"] = TenantIdValue,
            },
        };

        private IResult Jwks()
        {
            var parameters = _trustedKey.ExportParameters(includePrivateParameters: false);
            var jwk = new JsonWebKey
            {
                Kty = "RSA",
                Kid = TrustedKeyId,
                Use = "sig",
                Alg = SecurityAlgorithms.RsaSha256,
                N = Base64UrlEncoder.Encode(parameters.Modulus),
                E = Base64UrlEncoder.Encode(parameters.Exponent),
            };
            return Results.Json(new { keys = new[] { jwk } });
        }

        private string CreateDelegatedToken(RSA signingKey) => CreateDelegatedToken(signingKey, CommerceAuth.CustomerEdgeClientId);

        private string CreateDelegatedToken(RSA signingKey, string authorizedParty) => CreateToken(
            signingKey,
            [CommerceAuth.OrdersHttpAudience, "account"],
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["sub"] = Subject,
                ["azp"] = authorizedParty,
                ["organization"] = OrganizationClaim(),
                ["resource_access"] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    [CommerceAuth.OrdersHttpAudience] = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["roles"] = new[] { CommerceAuth.CustomerPermission },
                    },
                },
            });

        private string CreateToken(
            RSA signingKey,
            string[] audiences,
            IReadOnlyDictionary<string, object> claims)
        {
            var descriptor = new SecurityTokenDescriptor
            {
                Issuer = Issuer.AbsoluteUri.TrimEnd('/'),
                Expires = DateTime.UtcNow.AddMinutes(5),
                NotBefore = DateTime.UtcNow.AddMinutes(-1),
                IssuedAt = DateTime.UtcNow,
                TokenType = "Bearer",
                SigningCredentials = new SigningCredentials(
                    new RsaSecurityKey(signingKey) { KeyId = TrustedKeyId },
                    SecurityAlgorithms.RsaSha256),
                Claims = new Dictionary<string, object>(claims, StringComparer.Ordinal),
            };
            foreach (var audience in audiences)
            {
                descriptor.Audiences.Add(audience);
            }

            return TokenHandler.CreateToken(descriptor);
        }

        private string RealmBase() => BaseUrl.AbsoluteUri.TrimEnd('/') + "/realms/" + RealmName;

        private IResult MetadataDocument() => Results.Json(new
        {
            issuer = RealmBase(),
            jwks_uri = RealmBase() + "/protocol/openid-connect/certs",
            token_endpoint = RealmBase() + "/protocol/openid-connect/token",
            authorization_endpoint = RealmBase() + "/protocol/openid-connect/auth",
            response_types_supported = CodeResponseTypes,
            subject_types_supported = PublicSubjectTypes,
            id_token_signing_alg_values_supported = RsaSigningAlgorithms,
        });

        private IResult TokenResponse() => Results.Json(new
        {
            access_token = _delegatedToken,
            token_type = "Bearer",
            expires_in = 300,
        });
    }

    private sealed class GatewayProcess : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly SocketsHttpHandler _handler;

        private GatewayProcess(WebApplication application, Uri address)
        {
            _application = application;
            _handler = CommerceEdgeTls.CreateHandler();
            Client = new HttpClient(_handler, disposeHandler: false) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
        }

        internal HttpClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            _handler.Dispose();
            try
            {
                await _application.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await _application.DisposeAsync().ConfigureAwait(false);
            }
        }

        internal static async Task<GatewayProcess> StartAsync(
            FakeCommerceBackend backend,
            FakeIdentityProvider identity,
            CancellationToken cancellationToken)
        {
            var application = CustomerGatewayHost.Build(Settings(backend, identity), builder =>
            {
                CommerceEdgeTls.Configure(builder);
                _ = builder.Services.RemoveAll<ITenantDirectory>();
                _ = builder.Services.AddSingleton<ITenantDirectory>(new ActiveTenantDirectory(Guid.Parse(FakeIdentityProvider.TenantIdValue)));
            });
            try
            {
                await application.StartAsync(cancellationToken).ConfigureAwait(false);
                return new GatewayProcess(application, BoundAddress(application));
            }
            catch
            {
                await application.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        private static Uri BoundAddress(WebApplication application)
        {
            var feature = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
                ?? throw new InvalidOperationException("The customer edge exposes no bound address.");
            return new Uri(feature.Addresses.Single());
        }

        private static string[] Settings(FakeCommerceBackend backend, FakeIdentityProvider identity) =>
        [
            "--environment=Testing",
            "--urls=https://127.0.0.1:0",
            "--Commerce:Orders:HttpAddress=" + backend.HttpAddress,
            "--Commerce:Transport=IsolatedDevelopment",
            "--Commerce:Directory:RedisConnectionString=127.0.0.1:1",
            "--Commerce:Directory:StandaloneRedis=true",
            "--Commerce:Directory:ReaderClientId=tenant-reader",
            "--Commerce:Directory:ReaderSecret=" + Guid.NewGuid().ToString("N"),
            "--Commerce:Identity:ServerUrl=" + identity.BaseUrl.AbsoluteUri.TrimEnd('/'),
            "--Commerce:Identity:Realm=edge-test",
            "--Commerce:Identity:PublicIssuer=" + identity.Issuer.AbsoluteUri.TrimEnd('/'),
            "--Commerce:Identity:TokenEndpoint=" + identity.TokenEndpoint,
            "--Commerce:Identity:Transport=IsolatedDevelopment",
            "--Commerce:Identity:ClientId=" + CommerceAuth.CustomerEdgeClientId,
            "--Commerce:Identity:ClientSecret=" + RandomNumberGenerator.GetHexString(48),
        ];
    }
}
