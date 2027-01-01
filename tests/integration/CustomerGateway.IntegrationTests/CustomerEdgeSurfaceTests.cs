using System.Globalization;
using System.Net;
using Shouldly;
using Xunit;

namespace CustomerGateway.IntegrationTests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods resume on xUnit's context.
#pragma warning disable CA1707 // Keep the requested suite-qualified migration witness name.

/// <summary>Proves the customer edge exposes only the documented Orders proxy surface.</summary>
/// <param name="keycloak">The shared disposable Keycloak realm.</param>
public sealed class CustomerEdgeSurfaceTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Checks audience isolation and forwarding to a new service version.</summary>
    /// <returns>The live surface and inventory assertions.</returns>
    [Fact]
    public async Task GatewayContractsExposeNoMutationSurface_CustomerGateway()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        var directory = Path.Combine(AppContext.BaseDirectory, "Contracts");
        var openApi = await File.ReadAllTextAsync(Path.Combine(directory, "customer.openapi.yaml"), cancellation);
        foreach (var forbidden in new[] { "/provision", "/delete", "mark-paid", "force-ready", "readiness-override", "markPaid", "forceReady" })
        {
            openApi.ShouldNotContain(forbidden, Case.Insensitive);
        }

        openApi.ShouldNotContain("getAdminCommerceCatalog", Case.Insensitive);
        openApi.ShouldNotContain("/tenants/{tenantId}/catalog", Case.Insensitive);

        var cluster = edge.ProxyConfig.Clusters.ShouldHaveSingleItem();
        cluster.ClusterId.ShouldBe("orders");
        cluster.Destinations.ShouldNotBeNull().Values.ShouldHaveSingleItem().Address.ShouldBe(edge.OrdersAddress.AbsoluteUri);
        var route = edge.ProxyConfig.Routes.ShouldHaveSingleItem();
        route.Match.Path.ShouldBe("/v{version:int:min(1)}/commerce/{**remainder}");
        route.AuthorizationPolicy.ShouldBe("commerce.customer");

        foreach (var probe in Probes())
        {
            using var request = CustomerEdgeHarness.Request(probe.Method, probe.Path, token.AccessToken);
            using var response = await edge.Client.SendAsync(request, cancellation);
            (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                .ShouldBeTrue(string.Create(CultureInfo.InvariantCulture, $"{probe.Method.Method} {probe.Path} returned {(int)response.StatusCode}"));
        }

        edge.Exchanges.ShouldBe(0);
        edge.Requests.ShouldBeEmpty();
        const string Target = "/v3/commerce/future";
        edge.Respond("PATCH", Target, 202, "{}");
        using var future = CustomerEdgeHarness.Request(HttpMethod.Patch, Target, token.AccessToken, "{}");
        using var forwarded = await edge.Client.SendAsync(future, cancellation);
        forwarded.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        edge.Exchanges.ShouldBe(1);
        edge.Requests.ShouldHaveSingleItem().Method.ShouldBe("PATCH");
    }

    /// <summary>Process health is local to the HTTPS edge and never authenticates to Orders or exchanges the caller.</summary>
    /// <returns>The local process health assertions.</returns>
    [Fact]
    public async Task CustomerGatewayOperationalProbesStayLocal()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        var address = edge.Client.BaseAddress.ShouldNotBeNull();
        edge.ListenerAddresses.ShouldHaveSingleItem().ShouldBe(address.GetLeftPart(UriPartial.Authority));
        address.Scheme.ShouldBe(Uri.UriSchemeHttps);
        (string Path, string Body)[] probes = [("/health/live", "live"), ("/health/startup", "started"), ("/health/ready", "ready")];
        foreach (var (path, body) in probes)
        {
            foreach (var bearer in new[] { null, token.AccessToken })
            {
                using var request = CustomerEdgeHarness.Request(HttpMethod.Get, path, bearer);
                using var response = await edge.Client.SendAsync(request, cancellation);
                response.StatusCode.ShouldBe(HttpStatusCode.OK);
                (await response.Content.ReadAsStringAsync(cancellation)).ShouldBe(body);
            }
        }

        edge.Exchanges.ShouldBe(0);
        edge.Requests.ShouldBeEmpty();
    }

    private static IEnumerable<(HttpMethod Method, string Path)> Probes()
    {
        yield return (HttpMethod.Get, "/v0/commerce/catalog");
        yield return (HttpMethod.Get, "/vx/commerce/catalog");
        yield return (HttpMethod.Get, "/v2/commerce-other/orders");
        yield return (HttpMethod.Post, "/internal/billing/v1/webhook");
        const string AdminOrders = "/v1/admin/commerce/tenants/11111111-1111-4111-8111-111111111111/orders";
        const string AdminDetail = AdminOrders + "/22222222-2222-4222-8222-222222222222";
        yield return (HttpMethod.Get, AdminOrders);
        yield return (HttpMethod.Get, "/v1/admin/commerce/tenants/11111111-1111-4111-8111-111111111111/catalog");
        yield return (HttpMethod.Get, AdminDetail);
        yield return (HttpMethod.Post, AdminDetail + "/decision");
        yield return (HttpMethod.Post, AdminDetail + "/placement-evidence");
        yield return (HttpMethod.Post, "/teck.cloud.commerce.orders.v2.Orders/CheckCurrentEntitlement");
        yield return (HttpMethod.Post, "/teck.cloud.commerce.licensing.v2.Licensing/GetCurrentLicense");
        yield return (HttpMethod.Post, "/teck.cloud.commerce.licensing.v2.Licensing/VerifyLicense");
        yield return (HttpMethod.Post, "/grpc.reflection.v1.ServerReflection/ServerReflectionInfo");
        foreach (var path in new[]
        {
            "/openapi", "/openapi/v1.json", "/scalar", "/scalar/v1", "/metrics", "/diagnostics", "/metadata",
            "/.well-known/openid-configuration", "/health", "/healthz", "/health/live/extra", "/health/diagnostics",
        })
        {
            yield return (HttpMethod.Get, path);
        }

        yield return (HttpMethod.Post, "/health/live");
        yield return (HttpMethod.Post, "/health/startup");
        yield return (HttpMethod.Post, "/health/ready");
    }
}
