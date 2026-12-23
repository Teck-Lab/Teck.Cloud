using System.Net;
using Microsoft.IdentityModel.JsonWebTokens;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace CustomerGateway.IntegrationTests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods resume on xUnit's context.

/// <summary>Proves the real customer principal is admitted before exchange and forwarding.</summary>
/// <param name="keycloak">The shared disposable Keycloak realm.</param>
[Collection(CustomerGatewaySuite.Name)]
public sealed class CustomerEdgeAdmissionTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>A missing bearer does not reach either dependency.</summary>
    /// <returns>The admission assertion task.</returns>
    [Fact]
    public Task CustomerEdgeRejectsMissingTokenBeforeExchange() =>
        AssertRejectedAsync(bearer: null, TestContext.Current.CancellationToken);

    /// <summary>A real storefront token from a different realm does not reach either dependency.</summary>
    /// <returns>The admission assertion task.</returns>
    [Fact]
    public async Task CustomerEdgeRejectsWrongIssuerBeforeExchange()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.SecondRealmStorefrontTokenAsync(cancellation);
        new JsonWebToken(token).Issuer.ShouldBe(keycloak.SecondRealmIssuer.AbsoluteUri);

        await AssertRejectedAsync(token, cancellation);
    }

    /// <summary>A real admin web token from the configured fixture issuer is not a customer ingress token.</summary>
    /// <returns>The admission assertion task.</returns>
    [Fact]
    public async Task CustomerEdgeRejectsAdminAudienceAndPartyBeforeExchange()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.StaffTokenAsync(keycloak.StaffFull, cancellation);
        var jwt = new JsonWebToken(token);
        jwt.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri);
        jwt.Audiences.ShouldContain(audience => string.Equals(audience, CommerceAuth.CommerceAdminGatewayAudience, StringComparison.Ordinal));
        jwt.GetPayloadValue<string>("azp").ShouldBe("admin");

        await AssertRejectedAsync(token, cancellation);
    }

    /// <summary>Rejects a trusted local token when exactly one of its audience and authorized party is wrong.</summary>
    /// <param name="audience">The single audience in the otherwise valid token.</param>
    /// <param name="authorizedParty">The authorized party in the token.</param>
    /// <returns>The admission assertion task.</returns>
    [Theory]
    [InlineData(CommerceAuth.CommerceAdminGatewayAudience, "storefront")]
    [InlineData(CommerceAuth.CommerceCustomerGatewayAudience, "admin")]
    public async Task CustomerEdgeRejectsWrongAudienceOrWrongPartyBeforeExchange(string audience, string authorizedParty)
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var identity = await CustomerEdgeIdentity.StartAsync(cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(identity.TenantId, identity.Settings, cancellation);

        await AssertRejectedAsync(edge, identity.IngressToken(audience, authorizedParty), cancellation);
    }

    /// <summary>Rejects both malformed tokens and well-shaped tokens with a damaged signature.</summary>
    /// <param name="malformed">Whether to send a non-JWT instead of mutating the signature of a real access token.</param>
    /// <returns>The admission assertion task.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CustomerEdgeRejectsInvalidIngressSignatureBeforeExchange(bool malformed)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var bearer = "not-a-jwt";
        if (!malformed)
        {
            var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
            var encoded = token.AccessToken;
            var signatureStart = encoded.LastIndexOf('.') + 1;
            bearer = encoded[..signatureStart] + (encoded[signatureStart] == 'A' ? 'B' : 'A') + encoded[(signatureStart + 1)..];
        }

        await AssertRejectedAsync(bearer, cancellation);
    }

    /// <summary>An authenticated principal missing commerce.customer is forbidden before delegation.</summary>
    /// <param name="method">The Orders operation verb.</param>
    /// <param name="path">The Orders operation path.</param>
    /// <returns>The authorization assertion task.</returns>
    [Theory]
    [InlineData("GET", CustomerEdgeHarness.DetailPath)]
    [InlineData("GET", CustomerEdgeHarness.OrdersPath)]
    [InlineData("POST", CustomerEdgeHarness.OrdersPath)]
    public async Task UnauthorizedCustomerIsDeniedBeforeDelegation(string method, string path)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenWithoutCommercePermissionAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        var create = string.Equals(method, "POST", StringComparison.Ordinal);
        using var request = CustomerEdgeHarness.Request(new HttpMethod(method), path, token, create ? "{\"basketRevision\":7}" : null);
        if (create)
        {
            _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString("D"));
        }

        using var response = await edge.Client.SendAsync(request, cancellation);

        await CustomerEdgeHarness.AssertProblemAsync(response, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden, cancellation);
        (await response.Content.ReadAsStringAsync(cancellation)).ShouldNotContain("\"order\"");
        edge.Exchanges.ShouldBe(0);
        edge.Requests.ShouldBeEmpty();
    }

    /// <summary>A create request without exactly one valid UUID key does not reach Keycloak or Orders.</summary>
    /// <param name="idempotencyKey">The key to send, or null to omit it.</param>
    /// <param name="repeat">Whether to submit a second individually valid key.</param>
    /// <returns>The idempotency assertion task.</returns>
    [Theory]
    [InlineData(null, false)]
    [InlineData("not-a-uuid", false)]
    [InlineData("11111111-1111-4111-8111-11111111111Z", false)]
    [InlineData("11111111-1111-4111-8111-111111111111", true)]
    public async Task CustomerEdgeRejectsInvalidIdempotencyKeyBeforeExchange(string? idempotencyKey, bool repeat)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        using var request = CustomerEdgeHarness.Request(HttpMethod.Post, CustomerEdgeHarness.OrdersPath, token.AccessToken, "{\"basketRevision\":7}");
        if (idempotencyKey is not null)
        {
            _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", repeat ? [idempotencyKey, "22222222-2222-4222-8222-222222222222"] : [idempotencyKey]);
        }

        using var response = await edge.Client.SendAsync(request, cancellation);

        await CustomerEdgeHarness.AssertProblemAsync(response, HttpStatusCode.BadRequest, CommerceErrorCodes.InvalidRequest, cancellation);
        edge.Exchanges.ShouldBe(0);
        edge.Requests.ShouldBeEmpty();
    }

    /// <summary>A real refusal of bad exchange credentials is unavailable, never an ingress-bearer fallback.</summary>
    /// <returns>The failed-exchange assertion task.</returns>
    [Fact]
    public async Task CustomerEdgeFailsClosedWhenKeycloakRefusesExchangeClient()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation, wrongClientSecret: true);
        edge.Respond("GET", CustomerEdgeHarness.DetailPath, 200, "{\"source\":\"orders\"}");
        using var request = CustomerEdgeHarness.Request(HttpMethod.Get, CustomerEdgeHarness.DetailPath, token.AccessToken);

        using var response = await edge.Client.SendAsync(request, cancellation);

        await CustomerEdgeHarness.AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable, cancellation);
        edge.Exchanges.ShouldBe(1);
        edge.Requests.ShouldBeEmpty();
    }

    private static async Task AssertRejectedAsync(CustomerEdgeHarness edge, string? bearer, CancellationToken cancellation)
    {
        using var request = CustomerEdgeHarness.Request(HttpMethod.Get, CustomerEdgeHarness.DetailPath, bearer);
        using var response = await edge.Client.SendAsync(request, cancellation);

        await CustomerEdgeHarness.AssertProblemAsync(response, HttpStatusCode.Unauthorized, CommerceErrorCodes.Unauthenticated, cancellation);
        edge.Exchanges.ShouldBe(0);
        edge.Requests.ShouldBeEmpty();
    }

    private async Task AssertRejectedAsync(string? bearer, CancellationToken cancellation)
    {
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        await AssertRejectedAsync(edge, bearer, cancellation);
    }
}
