using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Teck.Cloud.Commerce.Contracts;

namespace AdminGateway.IntegrationTests;

/// <summary>Loopback OIDC and token endpoint for synthetic inputs Keycloak does not issue.</summary>
internal sealed class AdminIdentityStub : IAsyncDisposable
{
    internal const string Realm = "commerce-admin-synthetic";
    internal const string OAuthRedirectPath = "/must-not-follow";

    private const string RealmPath = "/realms/" + Realm;
    private const string KeyId = "synthetic-admin-fixture";
    private const string Subject = "synthetic-staff-subject";
    private readonly WebApplication _application;
    private readonly RSA _trustedKey = RSA.Create(2048);
    private readonly RSA _untrustedKey = RSA.Create(2048);
    private readonly ConcurrentQueue<ExchangeRequest> _exchanges = new();
    private int _metadataRequests;
    private int _redirectRequests;

    private AdminIdentityStub(WebApplication application)
    {
        _application = application;
    }

    internal string ClientSecret { get; } = RandomNumberGenerator.GetHexString(48);

    internal Uri Origin { get; private set; } = null!;

    internal Uri Issuer => new(Origin, RealmPath);

    internal IReadOnlyList<ExchangeRequest> Exchanges => [.. _exchanges];

    internal int MetadataRequests => Volatile.Read(ref _metadataRequests);

    internal int RedirectRequests => Volatile.Read(ref _redirectRequests);

    internal bool InvalidDelegatedSignature { get; set; }

    internal HttpStatusCode? ExchangeFailure { get; set; }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await CommerceFixtureCleanup.StopAndDisposeAsync(_application, timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            _untrustedKey.Dispose();
            _trustedKey.Dispose();
        }
    }

    internal static async Task<AdminIdentityStub> StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.Logging.ClearProviders();
        _ = builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, static listener => listener.Protocols = HttpProtocols.Http1));
        var application = builder.Build();
        var identity = new AdminIdentityStub(application);
        try
        {
            identity.MapEndpoints();
            await application.StartAsync(cancellationToken).ConfigureAwait(false);
            identity.Origin = BoundLoopback.Read(application, Uri.UriSchemeHttp);
            return identity;
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, identity).ConfigureAwait(false);
            throw;
        }
    }

    internal string StaffToken(Action<JsonObject>? change = null, bool untrustedSignature = false)
    {
        var claims = Claims(CommerceAuth.CommerceAdminGatewayAudience, CommerceAuth.AdminWebClientId, Subject);
        claims["acr"] = "2";
        claims["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        claims["resource_access"] = new JsonObject
        {
            [CommerceAuth.CommerceAdminGatewayAudience] = new JsonObject
            {
                ["roles"] = new JsonArray(CommerceAuth.OrdersReadPermission, CommerceAuth.OrdersDecidePermission, CommerceAuth.PlacementRecordPermission),
            },
        };
        change?.Invoke(claims);
        return Sign(claims, untrustedSignature ? _untrustedKey : _trustedKey);
    }

    private static string Sign(JsonObject claims, RSA rsa)
    {
        var key = new RsaSecurityKey(rsa) { KeyId = KeyId };
        return new JsonWebTokenHandler().CreateToken(claims.ToJsonString(), new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
    }

    private JsonObject Claims(string audience, string authorizedParty, string subject)
    {
        var now = DateTimeOffset.UtcNow;
        return new JsonObject
        {
            ["iss"] = Issuer.AbsoluteUri,
            ["sub"] = subject,
            ["aud"] = new JsonArray(audience),
            ["azp"] = authorizedParty,
            ["typ"] = "Bearer",
            ["iat"] = now.AddSeconds(-1).ToUnixTimeSeconds(),
            ["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
        };
    }

    private void MapEndpoints()
    {
        _ = _application.MapGet(RealmPath + "/.well-known/openid-configuration", () =>
        {
            _ = Interlocked.Increment(ref _metadataRequests);
            return Results.Json(new JsonObject
            {
                ["issuer"] = Issuer.AbsoluteUri,
                ["jwks_uri"] = new Uri(Origin, RealmPath + "/protocol/openid-connect/certs").AbsoluteUri,
                ["token_endpoint"] = new Uri(Origin, RealmPath + "/protocol/openid-connect/token").AbsoluteUri,
                ["authorization_endpoint"] = new Uri(Origin, RealmPath + "/protocol/openid-connect/auth").AbsoluteUri,
                ["response_types_supported"] = new JsonArray("code"),
                ["subject_types_supported"] = new JsonArray("public"),
                ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
            });
        });
        _ = _application.MapGet(RealmPath + "/protocol/openid-connect/certs", Jwks);
        _ = _application.MapPost(RealmPath + "/protocol/openid-connect/token", (Delegate)ExchangeAsync);
        _ = _application.MapMethods(OAuthRedirectPath, ["GET", "POST"], () =>
        {
            _ = Interlocked.Increment(ref _redirectRequests);
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        });
    }

    private IResult Jwks()
    {
        _ = Interlocked.Increment(ref _metadataRequests);
        var parameters = _trustedKey.ExportParameters(includePrivateParameters: false);
        return Results.Json(new JsonObject
        {
            ["keys"] = new JsonArray(new JsonObject
            {
                ["kty"] = "RSA",
                ["use"] = "sig",
                ["alg"] = "RS256",
                ["kid"] = KeyId,
                ["n"] = Base64UrlEncoder.Encode(parameters.Modulus),
                ["e"] = Base64UrlEncoder.Encode(parameters.Exponent),
            }),
        });
    }

    private async Task<IResult> ExchangeAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var subjectToken = form["subject_token"].ToString();
        var clientId = form["client_id"].ToString();
        _exchanges.Enqueue(new ExchangeRequest(form["grant_type"].ToString(), clientId, form["audience"].ToString(), form.ContainsKey("scope"), subjectToken));
        if (ExchangeFailure == HttpStatusCode.TemporaryRedirect)
        {
            return Results.Redirect(OAuthRedirectPath, preserveMethod: true);
        }

        if (ExchangeFailure is { } failure)
        {
            return Results.Json(new JsonObject { ["error"] = "fixture-provider-detail" }, statusCode: (int)failure);
        }

        var subject = new JsonWebToken(subjectToken).Subject;
        var claims = Claims(CommerceAuth.OrdersHttpAudience, clientId, subject);
        return Results.Json(new JsonObject
        {
            ["access_token"] = Sign(claims, InvalidDelegatedSignature ? _untrustedKey : _trustedKey),
            ["expires_in"] = 300,
            ["token_type"] = "Bearer",
        });
    }

    internal sealed record ExchangeRequest(string GrantType, string ClientId, string Audience, bool HasScope, string SubjectToken);
}
