using System.Globalization;
using System.Net;
using System.Text.Json;
using Shouldly;
using Xunit;

namespace CustomerGateway.IntegrationTests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods resume on xUnit's context.
#pragma warning disable CA1707 // Keep the requested suite-qualified migration witness name.

/// <summary>Proves the customer edge exposes only the documented Orders proxy surface.</summary>
/// <param name="keycloak">The shared disposable Keycloak realm.</param>
public sealed class CustomerEdgeSurfaceTests(CommerceKeycloakFixture keycloak)
{
    /// <summary>Checks the effective YARP inventory and authenticated probes for forbidden aliases and routes.</summary>
    /// <returns>The live surface and inventory assertions.</returns>
    [Fact]
    public async Task GatewayContractsExposeNoMutationSurface_CustomerGateway()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var token = await keycloak.CustomerTokenAsync(keycloak.CustomerA, cancellation);
        await using var edge = await CustomerEdgeHarness.StartAsync(keycloak, cancellation);
        var directory = Path.Combine(AppContext.BaseDirectory, "Contracts");
        var topology = await File.ReadAllBytesAsync(Path.Combine(directory, "edge-topology.json"), cancellation);
        using var document = JsonDocument.Parse(topology);
        var expected = document.RootElement.GetProperty("routes").EnumerateArray()
            .Where(route => string.Equals(route.GetProperty("edge").GetString(), "customer", StringComparison.Ordinal))
            .ToDictionary(route => route.GetProperty("operationId").GetString().ShouldNotBeNull(), StringComparer.Ordinal);
        expected.Count.ShouldBe(6);
        var openApi = await File.ReadAllTextAsync(Path.Combine(directory, "customer.openapi.yaml"), cancellation);
        foreach (var forbidden in new[] { "/provision", "/delete", "mark-paid", "force-ready", "readiness-override", "markPaid", "forceReady" })
        {
            openApi.ShouldNotContain(forbidden, Case.Insensitive);
        }

        openApi.ShouldNotContain("getAdminCommerceCatalog", Case.Insensitive);
        openApi.ShouldNotContain("/tenants/{tenantId}/catalog", Case.Insensitive);

        var cluster = edge.ProxyConfig.Clusters.ShouldHaveSingleItem();
        cluster.ClusterId.ShouldBe("orders-v1");
        cluster.Destinations.ShouldNotBeNull().Values.ShouldHaveSingleItem().Address.ShouldBe(edge.OrdersAddress.AbsoluteUri);
        var routes = edge.ProxyConfig.Routes;
        routes.Select(route => route.RouteId).Order(StringComparer.Ordinal).ShouldBe(expected.Keys.Order(StringComparer.Ordinal));
        foreach (var route in routes)
        {
            var contract = expected[route.RouteId];
            route.ClusterId.ShouldBe(contract.GetProperty("clusterId").GetString());
            route.Match.Path.ShouldBe(contract.GetProperty("path").GetString());
            route.Match.Methods.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(contract.GetProperty("method").GetString());
            route.AuthorizationPolicy.ShouldBe("commerce.customer");
        }

        foreach (var probe in Probes())
        {
            using var request = CustomerEdgeHarness.Request(probe.Method, probe.Path, token.AccessToken);
            using var response = await edge.Client.SendAsync(request, cancellation);
            (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                .ShouldBeTrue(string.Create(CultureInfo.InvariantCulture, $"{probe.Method.Method} {probe.Path} returned {(int)response.StatusCode}"));
        }

        edge.Exchanges.ShouldBe(0);
        edge.Requests.ShouldBeEmpty();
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
        foreach (var operation in new[]
        {
            (HttpMethod.Get, "/v1/commerce/catalog"),
            (HttpMethod.Get, "/v1/commerce/basket"),
            (HttpMethod.Put, "/v1/commerce/basket"),
            (HttpMethod.Get, CustomerEdgeHarness.OrdersPath),
            (HttpMethod.Post, CustomerEdgeHarness.OrdersPath),
            (HttpMethod.Get, CustomerEdgeHarness.DetailPath),
        })
        {
            var (method, path) = operation;
            yield return (method, path + "/");
            yield return (method, path.Replace("/commerce/", "/Commerce/", StringComparison.Ordinal));

            // GET /v1/commerce/orders/{single-segment} is the documented detail template, not an alias.
            if (!(method == HttpMethod.Get && string.Equals(path, CustomerEdgeHarness.OrdersPath, StringComparison.Ordinal)))
            {
                yield return (method, path + "/extra");
            }
        }

        yield return (HttpMethod.Delete, CustomerEdgeHarness.OrdersPath);
        yield return (HttpMethod.Post, "/v1/commerce/catalog");
        yield return (HttpMethod.Get, "/v1/commerce/order/22222222-2222-4222-8222-222222222222");
        yield return (HttpMethod.Post, "/v1/commerce/orders/provision");
        yield return (HttpMethod.Post, CustomerEdgeHarness.DetailPath + "/mark-paid");
        yield return (HttpMethod.Post, CustomerEdgeHarness.DetailPath + "/force-ready");
        yield return (HttpMethod.Post, CustomerEdgeHarness.DetailPath + "/readiness-override");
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
