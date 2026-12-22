using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using WireMock;
using Xunit;

namespace CustomerGateway.IntegrationTests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods resume on xUnit's context.
#pragma warning disable CA1707 // Keep the requested suite-qualified migration witness name.

/// <summary>Proves the six customer operations use the Orders HTTP wire and the real realm exchange.</summary>
/// <param name="keycloak">The shared disposable Keycloak realm.</param>
[Collection(CustomerGatewaySuite.Name)]
public sealed class CustomerEdgeForwardingTests(CommerceKeycloakFixture keycloak)
{
    private const string CorrelationHeader = "X-Correlation-ID";
    private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
    private const string ExactQuery = "?limit=17&cursor=next%2Fpage%2B%3D&tag=a+b&tag=a%20b&empty=";
    private const string UpstreamBody = "{ \"marker\": \"Orders HTTP response\", \"order\": null }\n";

    private static readonly string[] HostileHeaders =
    [
        "Cookie", "Proxy-Authorization", "X-Tenant-Id", "X-Actor-Id", "X-Actor", "X-Roles", "X-Role",
        "X-Organization", "X-Organization-Id", "X-Organization-Alias", "X-Forwarded-For", "X-Forwarded-Host",
        "X-Forwarded-Proto", "X-Forwarded-Port", "X-Forwarded-Prefix", "Forwarded", "X-Real-IP",
        "X-Original-URL", "X-Rewrite-URL", "X-Custom-Header",
    ];

    /// <summary>Relays the method, path, original query, allowed headers, body and declared success for non-create routes.</summary>
    /// <param name="method">The documented HTTP verb.</param>
    /// <param name="path">The exact public path.</param>
    /// <param name="body">The raw request body, when present.</param>
    /// <returns>The wire assertions.</returns>
    [Theory]
    [InlineData("GET", "/v1/commerce/catalog", null)]
    [InlineData("GET", "/v1/commerce/basket", null)]
    [InlineData("PUT", "/v1/commerce/basket", "{\n \"offerId\": \"postgres-shared-monthly\", \"addOnCodes\": [], \"expectedRevision\": 7\n}\n")]
    [InlineData("GET", CustomerEdgeHarness.OrdersPath, null)]
    [InlineData("GET", CustomerEdgeHarness.DetailPath, null)]
    public Task CustomerEdgeForwardsDocumentedRouteOnOrdersHttp(string method, string path, string? body) =>
        AssertForwardingAsync(method, path, body, HttpStatusCode.OK, idempotencyKey: null);

    /// <summary>Relays a create body and the validated UUID idempotency key exactly as received.</summary>
    /// <returns>The create forwarding assertions.</returns>
    [Fact]
    public Task CustomerEdgeForwardsCreateBodyAndValidatedIdempotencyKey() =>
        AssertForwardingAsync("POST", CustomerEdgeHarness.OrdersPath, "{\n  \"basketRevision\":7\n}\n", HttpStatusCode.Created, Guid.NewGuid().ToString("D"));

    /// <summary>Regenerates missing, malformed, oversized or repeated correlation IDs on the wire.</summary>
    /// <param name="supplied">The caller's correlation value, or null when omitted.</param>
    /// <param name="duplicate">Whether to send two individually valid values.</param>
    /// <returns>The forwarded header assertions.</returns>
    [Theory]
    [InlineData(null, false)]
    [InlineData("bad value!", false)]
    [InlineData("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._-", false)]
    [InlineData("corr-1", true)]
    public async Task CustomerEdgeReplacesInvalidOrMissingCorrelationId(string? supplied, bool duplicate)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        edge.Respond("GET", CustomerEdgeHarness.OrdersPath, 200, UpstreamBody);
        using var request = CustomerEdgeHarness.Request(HttpMethod.Get, CustomerEdgeHarness.OrdersPath, token.AccessToken);
        if (supplied is not null)
        {
            _ = request.Headers.TryAddWithoutValidation(CorrelationHeader, duplicate ? [supplied, "corr-2"] : [supplied]);
        }

        using var response = await edge.Client.SendAsync(request, cancellation);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        edge.Exchanges.ShouldBe(1);
        var actual = CustomerEdgeHarness.Header(edge.Requests.ShouldHaveSingleItem(), CorrelationHeader);
        actual.ShouldNotBe(supplied, StringComparer.Ordinal);
        Guid.TryParseExact(actual, "D", out var generated).ShouldBeTrue();
        generated.ShouldNotBe(Guid.Empty);
    }

    /// <summary>A caller's tenant or organization headers cannot replace the organization preserved by delegation.</summary>
    /// <param name="method">The Orders operation verb.</param>
    /// <param name="path">The Orders operation path.</param>
    /// <returns>The tenant witness.</returns>
    [Theory]
    [InlineData("GET", CustomerEdgeHarness.DetailPath)]
    [InlineData("GET", CustomerEdgeHarness.OrdersPath)]
    [InlineData("POST", CustomerEdgeHarness.OrdersPath)]
    public async Task CallerTenantHeaderDoesNotChangeValidatedScope_CustomerGateway(string method, string path)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        var create = string.Equals(method, "POST", StringComparison.Ordinal);
        var status = create ? HttpStatusCode.Created : HttpStatusCode.OK;
        edge.Respond(method, path, (int)status, UpstreamBody);
        using var request = CustomerEdgeHarness.Request(new HttpMethod(method), path + ExactQuery, token.AccessToken, create ? "{\"basketRevision\":7}" : null);
        if (create)
        {
            _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString("D"));
        }

        var spoofedTenant = keycloak.TenantTwoId.ToString("D");
        string[] forgedHeaders = ["X-Tenant-Id", "teck-tenant-id", CommerceAuth.TenantBindingMetadataKey, "X-Organization-Id", "X-Organization-Alias"];
        foreach (var header in forgedHeaders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var value = string.Equals(header, "X-Organization-Alias", StringComparison.Ordinal) ? keycloak.TenantTwoAlias : spoofedTenant;
            _ = request.Headers.TryAddWithoutValidation(header, value);
        }

        using var response = await edge.Client.SendAsync(request, cancellation);

        await AssertSuccessAsync(response, status, cancellation);
        AssertExchange(edge);
        var forwarded = edge.Requests.ShouldHaveSingleItem();
        forwarded.Method.ShouldBe(method);
        forwarded.Path.ShouldBe(path);
        edge.RawTargets.ShouldHaveSingleItem().ShouldBe(path + ExactQuery);
        foreach (var header in forgedHeaders)
        {
            CustomerEdgeHarness.Header(forwarded, header).ShouldBeNull(header);
        }

        AssertDelegation(forwarded, token);
    }

    private static void AssertExchange(CustomerEdgeHarness edge)
    {
        var exchange = edge.ExchangeRequests.ShouldHaveSingleItem();
        exchange.GrantType.ShouldBe("urn:ietf:params:oauth:grant-type:token-exchange");
        exchange.Audience.ShouldBe("commerce-orders-http");
        exchange.Scope.ShouldBe("organization:commerce-tenant-one");
        exchange.ClientId.ShouldBe("commerce-customer-gateway");
    }

    private static void AssertTraceParent(string forwardedTraceParent)
    {
        var traceParts = forwardedTraceParent.Split('-');
        traceParts.Length.ShouldBe(4);
        traceParts[0].Length.ShouldBe(2);
        traceParts[1].Length.ShouldBe(32);
        traceParts[1].All(char.IsAsciiHexDigitLower).ShouldBeTrue();
        traceParts[2].Length.ShouldBe(16);
        traceParts[2].All(char.IsAsciiHexDigitLower).ShouldBeTrue();
        traceParts[3].Length.ShouldBe(2);
        traceParts[3].All(char.IsAsciiHexDigitLower).ShouldBeTrue();
    }

    private static void AssertDelegation(IRequestMessage request, CustomerToken ingress)
    {
        var authorization = CustomerEdgeHarness.Header(request, "Authorization").ShouldNotBeNull();
        authorization.ShouldStartWith("Bearer ");
        var delegated = authorization["Bearer ".Length..];
        string.Equals(delegated, ingress.AccessToken, StringComparison.Ordinal).ShouldBeFalse("the original bearer cannot reach Orders");
        var jwt = new JsonWebToken(delegated);
        var inbound = new JsonWebToken(ingress.AccessToken);
        jwt.Issuer.ShouldBe(inbound.Issuer);
        jwt.Audiences.ShouldContain(audience => string.Equals(audience, "commerce-orders-http", StringComparison.Ordinal));
        jwt.Audiences.ShouldNotContain(audience => string.Equals(audience, "commerce-customer-gateway", StringComparison.Ordinal));
        jwt.GetPayloadValue<string>("azp").ShouldBe("commerce-customer-gateway");
        jwt.Subject.ShouldBe(ingress.Account.SubjectId);

        var source = inbound.GetPayloadValue<JsonElement>("organization").EnumerateObject().ShouldHaveSingleItem();
        var organization = jwt.GetPayloadValue<JsonElement>("organization").EnumerateObject().ShouldHaveSingleItem();
        organization.Name.ShouldBe(source.Name);
        organization.Value.GetProperty("id").GetGuid().ShouldBe(ingress.Account.TenantId);
    }

    private static async Task AssertSuccessAsync(HttpResponseMessage response, HttpStatusCode status, CancellationToken cancellation)
    {
        response.StatusCode.ShouldBe(status);
        (response.Content.Headers.ContentType?.MediaType).ShouldBe("application/json");
        (await response.Content.ReadAsByteArrayAsync(cancellation)).ShouldBe(Encoding.UTF8.GetBytes(UpstreamBody));
    }

    private async Task AssertForwardingAsync(string method, string path, string? body, HttpStatusCode status, string? idempotencyKey)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        edge.Respond(method, path, (int)status, UpstreamBody, "application/json", ("X-Orders-Witness", "upstream"), ("Cache-Control", "no-store"), ("Set-Cookie", "upstream=not-for-the-caller"));
        using var request = CustomerEdgeHarness.Request(new HttpMethod(method), path + ExactQuery, token.AccessToken, body);
        _ = request.Headers.TryAddWithoutValidation("Accept", "application/json");
        _ = request.Headers.TryAddWithoutValidation(CorrelationHeader, "corr-1");
        _ = request.Headers.TryAddWithoutValidation("traceparent", TraceParent);
        _ = request.Headers.TryAddWithoutValidation("tracestate", "vendor=value");
        _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey ?? Guid.NewGuid().ToString("D"));
        foreach (var header in HostileHeaders)
        {
            _ = request.Headers.TryAddWithoutValidation(header, "caller-value");
        }

        using var response = await edge.Client.SendAsync(request, cancellation);

        await AssertSuccessAsync(response, status, cancellation);
        response.Headers.GetValues("X-Orders-Witness").ShouldHaveSingleItem().ShouldBe("upstream");
        response.Headers.CacheControl.ShouldNotBeNull().NoStore.ShouldBeTrue();
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        AssertExchange(edge);
        var forwarded = edge.Requests.ShouldHaveSingleItem();
        forwarded.Method.ShouldBe(method);
        forwarded.Path.ShouldBe(path);
        edge.RawTargets.ShouldHaveSingleItem().ShouldBe(path + ExactQuery);
        (forwarded.BodyAsBytes ?? []).ShouldBe(body is null ? [] : Encoding.UTF8.GetBytes(body));
        CustomerEdgeHarness.Header(forwarded, "Content-Type").ShouldBe(body is null ? null : "application/json; charset=utf-8");
        CustomerEdgeHarness.Header(forwarded, "Idempotency-Key").ShouldBe(idempotencyKey);
        CustomerEdgeHarness.Header(forwarded, "Host").ShouldBe(edge.OrdersAddress.Authority);
        CustomerEdgeHarness.Header(forwarded, "Accept").ShouldBe("application/json");
        CustomerEdgeHarness.Header(forwarded, CorrelationHeader).ShouldBe("corr-1");
        AssertTraceParent(CustomerEdgeHarness.Header(forwarded, "traceparent").ShouldNotBeNull());
        CustomerEdgeHarness.Header(forwarded, "tracestate").ShouldBe("vendor=value");
        foreach (var header in HostileHeaders)
        {
            CustomerEdgeHarness.Header(forwarded, header).ShouldBeNull(header);
        }

        new JsonWebToken(token.AccessToken).Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri);
        AssertDelegation(forwarded, token);
    }
}
