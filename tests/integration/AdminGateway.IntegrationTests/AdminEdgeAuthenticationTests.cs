using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Infrastructure.Auth;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace AdminGateway.IntegrationTests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods preserve the test context.
#pragma warning disable CA1707 // Keep the requested AdminGateway migration-ledger test name.

/// <summary>Exercises the edge with synthetic identity-provider replies and signed claim profiles.</summary>
public sealed class AdminEdgeAuthenticationTests
{
    private const string ProviderMarker = "fixture-provider-detail";
    private static readonly string OrdersPath = AdminStaffRoutes.Expand(AdminStaffRoutes.OrdersTemplate, Guid.NewGuid(), Guid.NewGuid());

    /// <summary>Password login requires isolated Development and either loopback or an explicit preview.</summary>
    /// <param name="environment">The host environment.</param>
    /// <param name="host">The configured realm host.</param>
    /// <param name="preview">Whether this realm is marked as a preview.</param>
    /// <param name="transport">The configured identity transport.</param>
    [Theory]
    [InlineData("Production", "127.0.0.1", false, IdentityTransport.IsolatedDevelopment)]
    [InlineData("Production", "identity.example", true, IdentityTransport.IsolatedDevelopment)]
    [InlineData("Development", "identity.example", false, IdentityTransport.IsolatedDevelopment)]
    [InlineData("Development", "identity.example", true, IdentityTransport.Https)]
    public void PasswordLoginFailsClosed(string environment, string host, bool preview, IdentityTransport transport)
    {
        var options = new CommerceAuthOptions
        {
            Realm = "commerce-admin",
            ServerUrl = new Uri("https://" + host),
            Transport = transport,
            IsolatedPreview = preview,
            LocalPasswordSignIn = true,
        };
        var services = new ServiceCollection();
        var exception = Should.Throw<InvalidOperationException>(() => services.AddCommerceAdminGatewayAuth(options, environment));
        exception.Message.ShouldContain("Password-only staff login");
    }

    /// <summary>An explicitly isolated private preview may use password-only staff login outside loopback.</summary>
    [Fact]
    public void PasswordLoginAllowsExplicitIsolatedPreview()
    {
        var options = new CommerceAuthOptions
        {
            Realm = "commerce-admin",
            ServerUrl = new Uri("https://auth-0123456789abcdef.dev.tecklab.dk"),
            Transport = IdentityTransport.IsolatedDevelopment,
            LocalPasswordSignIn = true,
            IsolatedPreview = true,
            TokenEndpoint = new Uri("https://auth-0123456789abcdef.dev.tecklab.dk/realms/commerce-admin/protocol/openid-connect/token"),
            ClientId = CommerceAuth.AdminEdgeClientId,
            ClientSecret = "preview-secret",
        };
        var services = new ServiceCollection();
        _ = Should.NotThrow(() => services.AddCommerceAdminGatewayAuth(options, "Development"));
    }

    /// <summary>Both ingress and exchanged credentials must bear the configured realm signature.</summary>
    /// <returns>The authentication and token-exchange assertions.</returns>
    [Fact]
    public async Task AdminExchangeRejectsInvalidSignature()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await AdminIdentityStub.StartAsync(ct);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, ct);
        var valid = identity.StaffToken();
        var signatureStart = valid.LastIndexOf('.', StringComparison.Ordinal) + 1;
        var tampered = valid[..signatureStart] + (valid[signatureStart] == 'A' ? 'B' : 'A') + valid[(signatureStart + 1)..];
        foreach (var ingress in new[] { tampered, identity.StaffToken(untrustedSignature: true) })
        {
            using var invalid = await GetOrdersAsync(edge, ingress, ct);
            await AdminStaffRoutes.AssertProblemAsync(invalid, HttpStatusCode.Unauthorized, CommerceErrorCodes.Unauthenticated, ct);
        }

        identity.Exchanges.ShouldBeEmpty();
        edge.Requests.ShouldBeEmpty();
        identity.InvalidDelegatedSignature = true;
        using var rejected = await GetOrdersAsync(edge, valid, ct);
        await AdminStaffRoutes.AssertProblemAsync(rejected, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden, ct);
        var exchange = identity.Exchanges.Single();
        exchange.GrantType.ShouldBe("urn:ietf:params:oauth:grant-type:token-exchange");
        exchange.ClientId.ShouldBe(CommerceAuth.AdminEdgeClientId);
        exchange.Audience.ShouldBe(CommerceAuth.OrdersHttpAudience);
        exchange.HasScope.ShouldBeFalse();
        string.Equals(exchange.SubjectToken, valid, StringComparison.Ordinal).ShouldBeTrue();
        edge.Requests.ShouldBeEmpty();

        identity.InvalidDelegatedSignature = false;
        using var accepted = await GetOrdersAsync(edge, valid, ct);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
        identity.Exchanges.Count.ShouldBe(2);
        edge.Requests.Count.ShouldBe(1);
    }

    /// <summary>The non-fixture profile requires the precise audience and one subject and rejects normal ID and refresh token profiles.</summary>
    /// <returns>The real JWT validation assertions.</returns>
    [Fact]
    public async Task AdminIngressRequiresExactAudienceSubjectAndAccessTokenType_AdminGateway()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await AdminIdentityStub.StartAsync(ct);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, ct, environment: "Development");
        (string Variant, Action<JsonObject> Change)[] invalid =
        [
            ("Orders HTTP only", claims => claims["aud"] = CommerceAuth.OrdersHttpAudience),
            ("extra Orders HTTP", claims => claims["aud"] = new JsonArray(CommerceAuth.CommerceAdminGatewayAudience, CommerceAuth.OrdersHttpAudience)),
            ("extra Orders gRPC", claims => claims["aud"] = new JsonArray(CommerceAuth.CommerceAdminGatewayAudience, CommerceAuth.OrdersGrpcAudience)),
            ("extra Licensing gRPC", claims => claims["aud"] = new JsonArray(CommerceAuth.CommerceAdminGatewayAudience, CommerceAuth.LicensingGrpcAudience)),
            ("extra Customer gateway", claims => claims["aud"] = new JsonArray(CommerceAuth.CommerceAdminGatewayAudience, CommerceAuth.CommerceCustomerGatewayAudience)),
            ("missing subject", claims => _ = claims.Remove("sub")),
            ("blank subject", claims => claims["sub"] = "  "),
            ("duplicated subject", claims => claims["sub"] = new JsonArray("staff-one", "staff-two")),
            ("missing authorized party", claims => _ = claims.Remove("azp")),
            ("wrong authorized party", claims => claims["azp"] = CommerceAuth.CustomerWebClientId),
            ("expired", Expire),
            ("ID token for the web client", UseIdTokenProfile),
            ("refresh token with no edge audience", UseRefreshTokenProfile),
        ];
        foreach (var (variant, change) in invalid)
        {
            using var response = await GetOrdersAsync(edge, identity.StaffToken(change), ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized, variant);
            await AdminStaffRoutes.AssertProblemAsync(response, HttpStatusCode.Unauthorized, CommerceErrorCodes.Unauthenticated, ct);
        }

        edge.Requests.ShouldBeEmpty();
        identity.Exchanges.ShouldBeEmpty();
        using var exact = await GetOrdersAsync(edge, identity.StaffToken(), ct);
        exact.StatusCode.ShouldBe(HttpStatusCode.OK);
        var accountAudience = identity.StaffToken(claims => claims["aud"] = new JsonArray(CommerceAuth.CommerceAdminGatewayAudience, "account"));
        using var account = await GetOrdersAsync(edge, accountAudience, ct);
        account.StatusCode.ShouldBe(HttpStatusCode.OK);
        edge.Requests.Count.ShouldBe(2);
        identity.Exchanges.Count.ShouldBe(2);
    }

    /// <summary>Preview accepts password-only staff but still checks authentication and the Orders read permission.</summary>
    /// <returns>The preview authorization assertions.</returns>
    [Fact]
    public async Task PasswordPreviewRequiresStaffPermission()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await AdminIdentityStub.StartAsync(ct);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, ct, environment: "Development", passwordPreview: true);
        using var anonymous = await GetOrdersAsync(edge, token: null, ct);
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var unprivileged = identity.StaffToken(claims =>
        {
            claims["acr"] = "1";
            _ = claims.Remove("resource_access");
        });
        using var denied = await GetOrdersAsync(edge, unprivileged, ct);
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        identity.Exchanges.ShouldBeEmpty();
        edge.Requests.ShouldBeEmpty();

        using var staff = await GetOrdersAsync(edge, identity.StaffToken(claims => claims["acr"] = "1"), ct);
        staff.StatusCode.ShouldBe(HttpStatusCode.OK);
        edge.Requests.Count.ShouldBe(1);
    }

    /// <summary>A managed MFA opt-in keeps the isolated preview marker but requires fresh ACR 2.</summary>
    /// <returns>The opted-in preview assurance assertions.</returns>
    [Fact]
    public async Task IsolatedPreviewWithoutPasswordSignInRequiresMfaAssurance()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await AdminIdentityStub.StartAsync(ct);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, ct, environment: "Development", isolatedPreview: true);
        using var denied = await GetOrdersAsync(edge, identity.StaffToken(claims => claims["acr"] = "1"), ct);
        await AdminStaffRoutes.AssertProblemAsync(denied, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden, ct);
        edge.Requests.ShouldBeEmpty();
        identity.Exchanges.ShouldBeEmpty();

        using var accepted = await GetOrdersAsync(edge, identity.StaffToken(), ct);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
        edge.Requests.Count.ShouldBe(1);
    }

    /// <summary>Default gateways require fresh ACR 2 while the Testing fixture accepts direct-grant assurance.</summary>
    /// <returns>The production-path assurance assertions.</returns>
    [Fact]
    public async Task AdminStaffPoliciesRequireFreshMfaAssuranceOutsideFixtureProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await AdminIdentityStub.StartAsync(ct);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, ct, environment: "Development");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Action<JsonObject>[] denied =
        [
            claims => claims["acr"] = "1",
            claims => _ = claims.Remove("auth_time"),
            claims => claims["auth_time"] = now - 301,
            claims => claims["auth_time"] = now + 60,
            claims => claims["acr"] = new JsonArray("2", "2"),
        ];
        var tenant = Guid.NewGuid();
        var order = Guid.NewGuid();
        foreach (var change in denied)
        {
            var token = identity.StaffToken(change);
            foreach (var route in AdminStaffRoutes.All)
            {
                using var request = AdminEdgeHarness.Request(route.Method, route.Path(tenant, order), token, route.Body);
                using var response = await edge.Client.SendAsync(request, ct);
                await AdminStaffRoutes.AssertProblemAsync(response, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden, ct);
            }
        }

        edge.Requests.ShouldBeEmpty();
        identity.Exchanges.ShouldBeEmpty();
        using var fresh = await GetOrdersAsync(edge, identity.StaffToken(), ct);
        fresh.StatusCode.ShouldBe(HttpStatusCode.OK);
        edge.Requests.Count.ShouldBe(1);

        await using var testing = await AdminEdgeHarness.StartAsync(identity, ct);
        using var accepted = await GetOrdersAsync(testing, identity.StaffToken(denied[0]), ct);
        accepted.StatusCode.ShouldBe(HttpStatusCode.OK);
        testing.Requests.Count.ShouldBe(1);
        identity.Exchanges.Count.ShouldBe(2);
    }

    /// <summary>Invalid or changed upstream configuration closes admission before authentication.</summary>
    /// <returns>The configuration reload assertions.</returns>
    [Fact]
    public async Task InvalidEdgeConfigurationReloadClosesAdmissionBeforeAuthentication()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await AdminIdentityStub.StartAsync(ct);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, ct);
        using var open = await GetOrdersAsync(edge, token: null, ct);
        await AdminStaffRoutes.AssertProblemAsync(open, HttpStatusCode.Unauthorized, CommerceErrorCodes.Unauthenticated, ct);
        var token = identity.StaffToken();
        foreach (var address in new[] { "not-an-origin", identity.Origin.AbsoluteUri })
        {
            edge.Reload("Commerce:Orders:HttpAddress", address);
            using var closed = await GetOrdersAsync(edge, token, ct);
            await AdminStaffRoutes.AssertProblemAsync(closed, HttpStatusCode.ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable, ct);
            identity.MetadataRequests.ShouldBe(0);
            identity.Exchanges.ShouldBeEmpty();
            edge.Requests.ShouldBeEmpty();
        }
    }

    /// <summary>Rejected exchange and redirect responses map to sanitized problems without retries or fallback.</summary>
    /// <param name="identityStatus">The OAuth endpoint response.</param>
    /// <param name="edgeStatus">The expected public response.</param>
    /// <param name="code">The public problem code.</param>
    /// <returns>The OAuth failure mapping assertions.</returns>
    [Theory]
    [InlineData(HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden)]
    [InlineData(HttpStatusCode.TemporaryRedirect, HttpStatusCode.ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable)]
    public async Task AdminEdgeMapsExchangeFailureWithoutFallback(HttpStatusCode identityStatus, HttpStatusCode edgeStatus, string code)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await AdminIdentityStub.StartAsync(ct);
        identity.ExchangeFailure = identityStatus;
        await using var edge = await AdminEdgeHarness.StartAsync(identity, ct);
        using var response = await GetOrdersAsync(edge, identity.StaffToken(), ct);
        await AdminStaffRoutes.AssertProblemAsync(response, edgeStatus, code, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        body.ShouldNotContain(ProviderMarker, Case.Sensitive);
        body.ShouldNotContain(AdminIdentityStub.OAuthRedirectPath, Case.Sensitive);
        response.Headers.Location.ShouldBeNull();
        identity.Exchanges.Count.ShouldBe(1);
        identity.RedirectRequests.ShouldBe(0);
        edge.Requests.ShouldBeEmpty();
    }

    private static void Expire(JsonObject claims)
    {
        claims["nbf"] = DateTimeOffset.UtcNow.AddMinutes(-11).ToUnixTimeSeconds();
        claims["exp"] = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
    }

    private static void UseIdTokenProfile(JsonObject claims)
    {
        claims["typ"] = "ID";
        claims["aud"] = CommerceAuth.AdminWebClientId;
    }

    private static void UseRefreshTokenProfile(JsonObject claims)
    {
        claims["typ"] = "Refresh";
        _ = claims.Remove("aud");
    }

    private static async Task<HttpResponseMessage> GetOrdersAsync(AdminEdgeHarness edge, string? token, CancellationToken cancellationToken)
    {
        using var request = AdminEdgeHarness.Request(HttpMethod.Get, OrdersPath, token);
        return await edge.Client.SendAsync(request, cancellationToken);
    }
}
