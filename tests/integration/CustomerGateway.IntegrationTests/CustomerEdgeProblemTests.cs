using System.Net;
using System.Text.Json;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;

namespace CustomerGateway.IntegrationTests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods resume on xUnit's context.
#pragma warning disable CA1707 // Keep the requested suite-qualified migration witness names.

/// <summary>Proves the edge preserves declared problem responses and does not retry or follow redirects.</summary>
/// <param name="keycloak">The shared disposable Keycloak realm.</param>
public sealed class CustomerEdgeProblemTests(CommerceKeycloakFixture keycloak)
{
    private const string Query = "?limit=17&cursor=next%2Fpage%3D";
    private const string ProblemMediaType = "application/problem+json";

    /// <summary>Relays the first declared Orders dependency problem without a fallback request on each Orders surface.</summary>
    /// <param name="method">The Orders operation verb.</param>
    /// <param name="path">The Orders operation path.</param>
    /// <returns>The Orders failure assertions.</returns>
    [Theory]
    [InlineData("GET", CustomerEdgeHarness.DetailPath)]
    [InlineData("GET", CustomerEdgeHarness.OrdersPath)]
    [InlineData("POST", CustomerEdgeHarness.OrdersPath)]
    public Task InitialOrdersProblemFailsClosed_CustomerGateway(string method, string path) =>
        AssertDeclaredProblemAsync(method, path, HttpStatusCode.ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable, "dependency-unavailable");

    /// <summary>A refused Orders connection fails the route without a fallback request on any customer surface.</summary>
    /// <param name="surface">The customer operation surface.</param>
    /// <returns>The transport failure assertions.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="surface"/> is not a defined customer surface.</exception>
    [Theory]
    [InlineData("Detail")]
    [InlineData("List")]
    [InlineData("Replay")]
    public async Task InitialOrdersTransportFailureFailsClosed_CustomerGateway(string surface)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        edge.StopOrders();
        var (method, path, body) = surface switch
        {
            "Detail" => (HttpMethod.Get, CustomerEdgeHarness.DetailPath, null),
            "List" => (HttpMethod.Get, CustomerEdgeHarness.OrdersPath, null),
            "Replay" => (HttpMethod.Post, CustomerEdgeHarness.OrdersPath, "{\"basketRevision\":7}"),
            _ => throw new ArgumentOutOfRangeException(nameof(surface)),
        };
        using var request = CustomerEdgeHarness.Request(method, path + Query, token.AccessToken, body);
        if (string.Equals(surface, "Replay", StringComparison.Ordinal))
        {
            _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString("D"));
        }

        using var response = await edge.Client.SendAsync(request, cancellation);

        await CustomerEdgeHarness.AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable, cancellation);
        (await response.Content.ReadAsStringAsync(cancellation)).ShouldNotContain("\"order\"");
        edge.Exchanges.ShouldBe(1);
        edge.Requests.ShouldBeEmpty();
    }

    /// <summary>Preserves the safe Orders not-found reason without looking up another order or license.</summary>
    /// <returns>The scoped not-found assertions.</returns>
    [Fact]
    public Task OrdersProblemIsNotRewrittenBeforeLicenseLookup_CustomerGateway() =>
        AssertDeclaredProblemAsync("GET", CustomerEdgeHarness.DetailPath, HttpStatusCode.NotFound, CommerceErrorCodes.NotFound, "not-found");

    /// <summary>Forwards service responses without interpreting the body, even for unknown status and code combinations.</summary>
    /// <param name="status">The scripted upstream status.</param>
    /// <param name="mediaType">The scripted upstream media type.</param>
    /// <param name="body">The scripted upstream body.</param>
    /// <returns>The response and call count assertions.</returns>
    [Theory]
    [InlineData(202, "application/json", "{\"source\":\"orders\"}")]
    [InlineData(502, "text/plain", "")]
    [InlineData(400, ProblemMediaType, """{"status":400,"errors":[{"name":"limit","reason":"Invalid","code":"range"}]}""")]
    [InlineData(500, "text/plain", "internal-upstream-error")]
    [InlineData(404, ProblemMediaType, "not-json")]
    [InlineData(404, ProblemMediaType, "{\"type\":\"urn:foreign\",\"title\":\"Not visible\",\"status\":404,\"code\":\"foreign\"}")]
    public async Task CustomerEdgePreservesOrdersResponses(int status, string mediaType, string body)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        const string Path = CustomerEdgeHarness.DetailPath;
        edge.Respond("GET", Path, status, body, mediaType, ("Set-Cookie", "session=private"), ("Authorization", "private"));
        using var request = CustomerEdgeHarness.Request(HttpMethod.Get, Path + Query, token.AccessToken);

        using var response = await edge.Client.SendAsync(request, cancellation);

        response.StatusCode.ShouldBe((HttpStatusCode)status);
        (response.Content.Headers.ContentType?.MediaType).ShouldBe(mediaType);
        (await response.Content.ReadAsStringAsync(cancellation)).ShouldBe(body);
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        response.Headers.Contains("Authorization").ShouldBeFalse();
        AssertSingleOrdersCall(edge, "GET", Path);
    }

    /// <summary>A created order retains its public resource location.</summary>
    /// <returns>The created response assertions.</returns>
    [Fact]
    public async Task CustomerEdgePreservesCreatedLocation()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        const string Path = CustomerEdgeHarness.OrdersPath;
        edge.Respond("POST", Path, 201, "{}", "application/json", ("Location", CustomerEdgeHarness.DetailPath));
        using var request = CustomerEdgeHarness.Request(HttpMethod.Post, Path + Query, token.AccessToken, "{}");
        _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString("D"));

        using var response = await edge.Client.SendAsync(request, cancellation);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        (response.Headers.Location?.OriginalString).ShouldBe(CustomerEdgeHarness.DetailPath);
        AssertSingleOrdersCall(edge, "POST", Path);
    }

    /// <summary>Redirects cannot expose a private destination or trigger a second request.</summary>
    /// <returns>The redirect assertions.</returns>
    [Fact]
    public async Task CustomerEdgeRejectsOrdersRedirects()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        const string Path = CustomerEdgeHarness.DetailPath;
        const string Body = "internal-redirect";
        edge.Respond("GET", "/unexpected-redirect-target", 200, "{\"source\":\"redirect-target\"}");
        edge.Respond("GET", Path, 302, Body, "text/plain", ("Location", new Uri(edge.OrdersAddress, "/unexpected-redirect-target").AbsoluteUri));
        using var request = CustomerEdgeHarness.Request(HttpMethod.Get, Path + Query, token.AccessToken);

        using var response = await edge.Client.SendAsync(request, cancellation);

        await CustomerEdgeHarness.AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable, cancellation);
        response.Headers.Location.ShouldBeNull();
        (await response.Content.ReadAsStringAsync(cancellation)).ShouldNotContain(Body);
        AssertSingleOrdersCall(edge, "GET", Path);
    }

    private static void AssertSingleOrdersCall(CustomerEdgeHarness edge, string method, string path)
    {
        edge.Exchanges.ShouldBe(1);
        var forwarded = edge.Requests.ShouldHaveSingleItem();
        forwarded.Method.ShouldBe(method);
        forwarded.Path.ShouldBe(path);
        edge.RawTargets.ShouldHaveSingleItem().ShouldBe(path + Query);
    }

    private async Task AssertDeclaredProblemAsync(string method, string path, HttpStatusCode status, string code, string typeSuffix)
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        var expected = JsonSerializer.Serialize(new
        {
            type = "https://api.teck.cloud/problems/" + typeSuffix,
            title = "Orders could not complete the request",
            status = (int)status,
            code,
            detail = "A safe upstream explanation",
            instance = path,
            traceId = "orders-trace",
        });
        edge.Respond(method, path, (int)status, expected, ProblemMediaType, ("Retry-After", "17"));
        using var request = CustomerEdgeHarness.Request(new HttpMethod(method), path + Query, token.AccessToken);
        if (string.Equals(method, "POST", StringComparison.Ordinal))
        {
            _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString("D"));
        }

        using var response = await edge.Client.SendAsync(request, cancellation);

        await CustomerEdgeHarness.AssertProblemAsync(response, status, code, cancellation);
        (await response.Content.ReadAsStringAsync(cancellation)).ShouldBe(expected);
        if (status == HttpStatusCode.ServiceUnavailable)
        {
            (response.Headers.RetryAfter?.Delta).ShouldBe(TimeSpan.FromSeconds(17));
        }

        AssertSingleOrdersCall(edge, method, path);
    }
}
