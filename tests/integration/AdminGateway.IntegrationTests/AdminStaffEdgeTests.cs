using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using WireMock;
using Xunit;
using Yarp.ReverseProxy.Configuration;

namespace AdminGateway.IntegrationTests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods preserve the test context.
#pragma warning disable CA1707 // Keep the requested AdminGateway migration-ledger test names.

/// <summary>Exercises the eight Admin operations with real Keycloak staff credentials and controlled Orders HTTP.</summary>
/// <param name="keycloak">The shared disposable Keycloak realms.</param>
public sealed partial class AdminStaffEdgeTests(CommerceKeycloakFixture keycloak)
{
    private const string CorrelationHeader = "X-Correlation-ID";
    private const string UpstreamMarker = "fixture-upstream-detail";
    private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";
    private static readonly (string Name, string Value)[] HostileHeaders =
    [
        ("Cookie", "session=synthetic"),
        ("Proxy-Authorization", "Basic Zml4dHVyZQ=="),
        ("X-Tenant-Id", "11111111-2222-4333-8444-555555555555"),
        ("X-Actor-Id", "caller-actor"),
        ("X-Actor", "caller-actor"),
        ("X-Roles", CommerceAuth.OrdersReadPermission),
        ("X-Role", CommerceAuth.OrdersReadPermission),
        ("X-Organization", "caller-org"),
        ("X-Organization-Id", "11111111-2222-4333-8444-666666666666"),
        ("X-Forwarded-For", "203.0.113.1"),
        ("X-Forwarded-Host", CommerceEdgeTls.AlternateHost),
        ("X-Forwarded-Proto", "https"),
        ("X-Forwarded-Port", "443"),
        ("Forwarded", "for=203.0.113.1"),
        ("X-Real-IP", "203.0.113.1"),
        ("X-Original-URL", "/admin"),
        ("X-Rewrite-URL", "/admin"),
        ("X-Custom-Header", "caller-controlled"),
        ("Idempotency-Key", "11111111-2222-4333-8444-777777777777"),
    ];

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CorrelationPattern { get; }

    [GeneratedRegex("^[0-9a-f]{2}-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TraceParentPattern { get; }

    /// <summary>Every route sends exactly one request with a fresh realm-bound delegated bearer.</summary>
    /// <returns>The route and response assertions.</returns>
    [Fact]
    public async Task AdminEdgeForwardsValidStaffOncePerRoute()
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct);
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        var ingress = new JsonWebToken(token);
        var order = Guid.NewGuid();
        var delegatedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in AdminStaffRoutes.All)
        {
            var target = route.Target(keycloak.TenantOneId, order);
            using var request = AdminEdgeHarness.Request(route.Method, target, token, route.Body);
            using var response = await edge.Client.SendAsync(request, ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, route.Id);
            response.Content.Headers.ContentType?.MediaType.ShouldBe("application/json", route.Id);
            (await response.Content.ReadAsByteArrayAsync(ct)).ShouldBe(Encoding.UTF8.GetBytes(AdminEdgeHarness.ResponseBody), route.Id);

            var forwarded = edge.Requests.Single(item => string.Equals(item.Path, route.Path(keycloak.TenantOneId, order), StringComparison.Ordinal));
            AssertForwardedRequest(forwarded, route, target);
            var delegated = AssertDelegatedBearer(forwarded, token, ingress.Subject);
            ResourceRoles(delegated, CommerceAuth.OrdersHttpAudience).ShouldContain(route.Permission, StringComparer.Ordinal, route.Id);
            delegated.Id.ShouldNotBeNullOrWhiteSpace();
            delegatedIds.Add(delegated.Id).ShouldBeTrue(route.Id + " reused an exchange token");
        }

        edge.Requests.Count.ShouldBe(8);
        edge.TokenExchanges.ShouldBe(8);
    }

    /// <summary>Only the allowlisted data and telemetry headers, raw target and original body leave the edge.</summary>
    /// <returns>The upstream request assertions.</returns>
    [Fact]
    public async Task AdminEdgeForwardsOnlyAllowlistedRequestHeadersAndRawRequestData()
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct);
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        var order = Guid.NewGuid();
        foreach (var route in AdminStaffRoutes.All)
        {
            var target = route.Target(keycloak.TenantOneId, order);
            using var request = AdminEdgeHarness.Request(route.Method, target, token, route.Body);
            AddCallerHeaders(request);
            using var response = await edge.Client.SendAsync(request, ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, route.Id);

            var forwarded = edge.Requests.Single(item => string.Equals(item.Path, route.Path(keycloak.TenantOneId, order), StringComparison.Ordinal));
            AssertForwardedRequest(forwarded, route, target);
            _ = AssertDelegatedBearer(forwarded, token, keycloak.StaffFull.SubjectId);
            AdminEdgeHarness.Header(forwarded, "Accept").ShouldBe("application/json", route.Id);
            AdminEdgeHarness.Header(forwarded, CorrelationHeader).ShouldBe("corr-1", route.Id);
            TraceParentPattern.IsMatch(AdminEdgeHarness.Header(forwarded, "traceparent").ShouldNotBeNull(route.Id)).ShouldBeTrue(route.Id);
            AdminEdgeHarness.Header(forwarded, "tracestate").ShouldBe("vendor=value", route.Id);
            AdminEdgeHarness.Header(forwarded, "Host").ShouldBe(edge.OrdersAddress.Authority, route.Id);
            if (route.Body is null)
            {
                AdminEdgeHarness.Header(forwarded, "Content-Type").ShouldBeNull(route.Id);
            }
            else
            {
                AdminEdgeHarness.Header(forwarded, "Content-Type").ShouldStartWith("application/json");
            }

            foreach (var (header, _) in HostileHeaders)
            {
                AdminEdgeHarness.Header(forwarded, header).ShouldBeNull(route.Id + " forwarded " + header);
            }
        }

        edge.Requests.Count.ShouldBe(8);
    }

    /// <summary>Invalid correlation IDs are replaced with a valid ID before forwarding.</summary>
    /// <returns>The correlation assertion task.</returns>
    [Fact]
    public async Task AdminEdgeReplacesInvalidCorrelationId()
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct);
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        var route = AdminStaffRoutes.All[0];
        using var request = AdminEdgeHarness.Request(route.Method, route.Target(keycloak.TenantOneId, Guid.NewGuid()), token);
        _ = request.Headers.TryAddWithoutValidation(CorrelationHeader, "bad value!");
        using var response = await edge.Client.SendAsync(request, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var correlation = AdminEdgeHarness.Header(edge.Requests.Single(), CorrelationHeader).ShouldNotBeNull();
        CorrelationPattern.IsMatch(correlation).ShouldBeTrue();
    }

    /// <summary>Invalid ingress credentials and roles never exchange or reach Orders.</summary>
    /// <param name="kind">The invalid credential or role variant.</param>
    /// <param name="expected">The exact edge rejection.</param>
    /// <returns>The per-route denial assertions.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The credential variant is not defined.</exception>
    [Theory]
    [InlineData("missing", HttpStatusCode.Unauthorized)]
    [InlineData("malformed", HttpStatusCode.Unauthorized)]
    [InlineData("second-realm", HttpStatusCode.Unauthorized)]
    [InlineData("customer", HttpStatusCode.Unauthorized)]
    [InlineData("wrong-azp", HttpStatusCode.Unauthorized)]
    [InlineData("wrong-resource", HttpStatusCode.Forbidden)]
    [InlineData("no-roles", HttpStatusCode.Forbidden)]
    public async Task AdminEdgeRejectsInvalidIngressBeforeBackendContact(string kind, HttpStatusCode expected)
    {
        var ct = TestContext.Current.CancellationToken;
        if (string.Equals(kind, "wrong-azp", StringComparison.Ordinal))
        {
            await using var identity = await AdminIdentityStub.StartAsync(ct);
            await using var syntheticEdge = await AdminEdgeHarness.StartAsync(identity, ct);
            var wrongParty = identity.StaffToken(claims => claims["azp"] = CommerceAuth.CustomerWebClientId);
            await AssertAllRoutesDeniedAsync(syntheticEdge, wrongParty, expected, ct);
            identity.Exchanges.ShouldBeEmpty();
            return;
        }

        var token = kind switch
        {
            "missing" => null,
            "malformed" => "not-a-jwt",
            "second-realm" => await keycloak.SecondRealmStaffTokenAsync(ct),
            "customer" => (await keycloak.CustomerTokenAsync(keycloak.CustomerA, ct)).AccessToken,
            "wrong-resource" => await keycloak.StaffTokenWrongResourceAsync(ct),
            "no-roles" => await keycloak.StaffTokenWithoutRolesAsync(ct),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        await AssertAllRoutesDeniedAsync(edge, token, expected, ct);
    }

    /// <summary>Staff with only ingress roles are admitted but their delegated bearer has no Orders roles.</summary>
    /// <returns>The exact forwarded identity and downstream denial assertions.</returns>
    [Fact]
    public async Task AdminEdgeForwardsIngressOnlyStaffForOrdersRoleEnforcement()
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await keycloak.StaffTokenIngressOnlyAsync(ct);
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        edge.Reply(HttpStatusCode.Forbidden, AdminStaffRoutes.ForbiddenProblem, "application/problem+json");
        var tenant = keycloak.TenantOneId;
        var order = Guid.NewGuid();
        foreach (var route in AdminStaffRoutes.All)
        {
            ResourceRoles(new JsonWebToken(token), CommerceAuth.CommerceAdminGatewayAudience).ShouldContain(route.Permission, StringComparer.Ordinal);
            using var request = AdminEdgeHarness.Request(route.Method, route.Path(tenant, order), token, route.Body);
            using var response = await edge.Client.SendAsync(request, ct);
            await AdminStaffRoutes.AssertProblemAsync(response, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden, ct);
            var forwarded = edge.Requests.Single(message => string.Equals(message.Path, route.Path(tenant, order), StringComparison.Ordinal));
            var delegated = AssertDelegatedBearer(forwarded, token, keycloak.StaffIngressOnly.SubjectId);
            ResourceRoles(delegated, CommerceAuth.OrdersHttpAudience).ShouldBeEmpty();
        }

        edge.Requests.Count.ShouldBe(8);
        edge.TokenExchanges.ShouldBe(8);
    }

    /// <summary>A valid customer cannot call any admin operation; staff policy runs before tenant syntax validation.</summary>
    /// <returns>The issuer and policy precedence assertions.</returns>
    [Fact]
    public async Task AdminOperationsDenyCustomerIngressAndPolicyPrecedesTenantValidation()
    {
        var ct = TestContext.Current.CancellationToken;
        var customer = (await keycloak.CustomerTokenAsync(keycloak.CustomerA, ct)).AccessToken;
        var readOnly = await keycloak.StaffTokenAsync(keycloak.StaffReadOnly, ct);
        var full = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct);
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        await AssertAllRoutesDeniedAsync(edge, customer, HttpStatusCode.Unauthorized, ct);

        foreach (var route in AdminStaffRoutes.All.Where(static route =>
            route.Template.Contains("{tenantId}", StringComparison.Ordinal)
            || route.Template.Contains("{orderId}", StringComparison.Ordinal)))
        {
            var invalid = route.InvalidSyntaxTarget();
            foreach (var (staff, mayCall) in new[] { (readOnly, route.Method == HttpMethod.Get), (full, true) })
            {
                using var request = AdminEdgeHarness.Request(route.Method, invalid, staff, route.Body);
                using var response = await edge.Client.SendAsync(request, ct);
                await AdminStaffRoutes.AssertProblemAsync(
                    response,
                    mayCall ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden,
                    mayCall ? CommerceErrorCodes.InvalidRequest : CommerceErrorCodes.Forbidden,
                    ct);
            }
        }

        edge.Requests.ShouldBeEmpty();
        edge.TokenExchanges.ShouldBe(0);
    }

    /// <summary>Each route requires its precise Admin gateway role, not just any staff role.</summary>
    /// <returns>The positive and negative role matrix assertions.</returns>
    [Fact]
    public async Task SameRealmStaffOperationRolesAreEnforcedPerOperation_AdminGateway()
    {
        var ct = TestContext.Current.CancellationToken;
        var staff = new[]
        {
            (Account: keycloak.StaffReadOnly, Role: CommerceAuth.OrdersReadPermission),
            (Account: keycloak.StaffDecideOnly, Role: CommerceAuth.OrdersDecidePermission),
            (Account: keycloak.StaffPlacementOnly, Role: CommerceAuth.PlacementRecordPermission),
        };
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        var order = Guid.NewGuid();
        var calls = 0;
        foreach (var (account, role) in staff)
        {
            var token = await keycloak.StaffTokenAsync(account, ct);
            ResourceRoles(new JsonWebToken(token), CommerceAuth.CommerceAdminGatewayAudience).ShouldBe([role]);
            foreach (var route in AdminStaffRoutes.All)
            {
                using var request = AdminEdgeHarness.Request(route.Method, route.Path(keycloak.TenantOneId, order), token, route.Body);
                using var response = await edge.Client.SendAsync(request, ct);
                if (string.Equals(route.Permission, role, StringComparison.Ordinal))
                {
                    response.StatusCode.ShouldBe(HttpStatusCode.OK, route.Id);
                    calls++;
                }
                else
                {
                    await AdminStaffRoutes.AssertProblemAsync(response, HttpStatusCode.Forbidden, CommerceErrorCodes.Forbidden, ct);
                }

                edge.Requests.Count.ShouldBe(calls, route.Id);
                edge.TokenExchanges.ShouldBe(calls, route.Id);
            }
        }
    }

    /// <summary>A real primary-realm staff token without roles is denied on every Admin route.</summary>
    /// <returns>The same-realm policy denial assertions.</returns>
    [Fact]
    public async Task SameRealmStaffWithoutRolesIsDeniedAtEveryCommerceBoundary_AdminGateway()
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await keycloak.StaffTokenWithoutRolesAsync(ct);
        var staff = new JsonWebToken(token);
        staff.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri.TrimEnd('/'));
        staff.Audiences.ShouldContain(CommerceAuth.CommerceAdminGatewayAudience, StringComparer.Ordinal);
        staff.Azp.ShouldBe(CommerceAuth.AdminWebClientId);
        staff.Subject.ShouldBe(keycloak.StaffNoRoles.SubjectId);
        ResourceRoles(staff, CommerceAuth.CommerceAdminGatewayAudience).ShouldBeEmpty();
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        await AssertAllRoutesDeniedAsync(edge, token, HttpStatusCode.Forbidden, ct);
    }

    /// <summary>Neither wrong-realm storefront nor claim-correct, shared-key staff tokens enter the Admin edge.</summary>
    /// <returns>The issuer isolation assertions.</returns>
    [Fact]
    public async Task SecondRealmSignedTokenIsDeniedOnEveryCommerceBoundary_AdminGateway()
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await keycloak.SecondRealmStaffTokenAsync(ct);
        var staff = new JsonWebToken(token);
        var primary = new JsonWebToken(await keycloak.StaffTokenAsync(keycloak.StaffFull, ct));
        staff.Issuer.ShouldBe(keycloak.SecondRealmIssuer.AbsoluteUri.TrimEnd('/'));
        staff.Audiences.ShouldContain(CommerceAuth.CommerceAdminGatewayAudience, StringComparer.Ordinal);
        staff.Azp.ShouldBe(CommerceAuth.AdminWebClientId);
        staff.Subject.ShouldNotBeNullOrWhiteSpace();
        staff.Kid.ShouldBe(primary.Kid, "the fixture shares signing keys to isolate the issuer check");
        ResourceRoles(staff, CommerceAuth.CommerceAdminGatewayAudience)
            .ShouldBe(AdminStaffRoutes.All.Select(static route => route.Permission).Distinct(StringComparer.Ordinal), ignoreOrder: true);

        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        await AssertAllRoutesDeniedAsync(edge, token, HttpStatusCode.Unauthorized, ct);
        await AssertAllRoutesDeniedAsync(edge, await keycloak.SecondRealmStorefrontTokenAsync(ct), HttpStatusCode.Unauthorized, ct);
    }

    /// <summary>The admin proxy preserves service responses and rejects redirects.</summary>
    /// <param name="status">The scripted upstream HTTP response code.</param>
    /// <param name="mediaType">The scripted upstream response media type.</param>
    /// <returns>The safe response mapping assertions.</returns>
    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect, "text/plain")]
    [InlineData(HttpStatusCode.Accepted, "application/json")]
    [InlineData(HttpStatusCode.InternalServerError, "application/problem+json")]
    [InlineData(HttpStatusCode.BadRequest, "application/problem+json")]
    public async Task AdminEdgeForwardsOrdersResponsesExceptRedirects(HttpStatusCode status, string mediaType)
    {
        var ct = TestContext.Current.CancellationToken;
        var token = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct);
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        var target = AdminStaffRoutes.All[0].Target(keycloak.TenantOneId, Guid.NewGuid());
        var location = status == HttpStatusCode.TemporaryRedirect ? new Uri(edge.OrdersAddress, "/must-not-follow").AbsoluteUri : null;
        const string Problem = """{"status":400,"errors":[{"name":"tenantId","reason":"Invalid","code":"format"}]}""";
        var body = status == HttpStatusCode.BadRequest ? Problem : UpstreamMarker;
        edge.Reply(status, body, mediaType, location);
        using var request = AdminEdgeHarness.Request(HttpMethod.Get, target, token);
        using var response = await edge.Client.SendAsync(request, ct);
        if (status == HttpStatusCode.TemporaryRedirect)
        {
            await AdminStaffRoutes.AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable, ct);
            (await response.Content.ReadAsStringAsync(ct)).ShouldNotContain(UpstreamMarker, Case.Sensitive);
        }
        else
        {
            response.StatusCode.ShouldBe(status);
            (response.Content.Headers.ContentType?.MediaType).ShouldBe(mediaType);
            (await response.Content.ReadAsStringAsync(ct)).ShouldBe(body);
        }

        response.Headers.Location.ShouldBeNull();
        new Uri(edge.Requests.Single().AbsoluteUrl).PathAndQuery.ShouldBe(target);
        edge.TokenExchanges.ShouldBe(1);
    }

    /// <summary>Only the four documented routes exist; no other mutation, customer, private RPC or catalogue route proxies traffic.</summary>
    /// <returns>The route inventory and live rejection assertions.</returns>
    [Fact]
    public async Task GatewayContractsExposeNoMutationSurface_AdminGateway()
    {
        var ct = TestContext.Current.CancellationToken;
        var contracts = Path.Combine(AppContext.BaseDirectory, "Contracts");
        using var topology = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(contracts, "edge-topology.json"), ct));
        topology.RootElement.GetProperty("schemaVersion").GetInt32().ShouldBe(1);
        var documented = topology.RootElement.GetProperty("routes").EnumerateArray().ToArray();
        var token = await keycloak.StaffTokenAsync(keycloak.StaffFull, ct);
        await using var edge = await AdminEdgeHarness.StartAsync(keycloak, ct);
        var yaml = await File.ReadAllTextAsync(Path.Combine(contracts, "admin.openapi.yaml"), ct);
        AssertInventory(edge, documented, ReadPermissions(yaml));
        foreach (var forbidden in new[] { "/provision", "/delete", "mark-paid", "force-ready", "readiness-override", "markPaid", "forceReady" })
        {
            yaml.ShouldNotContain(forbidden, Case.Insensitive);
        }

        var order = Guid.NewGuid();
        var detail = AdminStaffRoutes.Expand(AdminStaffRoutes.DetailTemplate, keycloak.TenantOneId, order);
        foreach (var customerRoute in documented.Where(static route => IsEdge(route, "customer")))
        {
            var path = AdminStaffRoutes.Expand(customerRoute.GetProperty("path").GetString()!, keycloak.TenantOneId, order);
            await AssertUnmappedAsync(new HttpMethod(customerRoute.GetProperty("method").GetString()!), path);
        }

        await AssertUnmappedAsync(HttpMethod.Delete, detail);
        await AssertUnmappedAsync(HttpMethod.Post, detail + "/force-ready");
        await AssertUnmappedAsync(HttpMethod.Post, detail + "/readiness-override");
        await AssertUnmappedAsync(HttpMethod.Post, detail + "/provision");
        await AssertUnmappedAsync(HttpMethod.Post, "/teck.cloud.commerce.orders.v2.Orders/CheckCurrentEntitlement");
        await AssertUnmappedAsync(HttpMethod.Post, "/teck.cloud.commerce.licensing.v2.Licensing/GetCurrentLicense");
        await AssertUnmappedAsync(HttpMethod.Post, "/teck.cloud.commerce.licensing.v2.Licensing/VerifyLicense");
        await AssertUnmappedAsync(HttpMethod.Get, "/openapi/orders-v1.json");
        await AssertUnmappedAsync(HttpMethod.Get, "/openapi/licensing-v1.json");
        await AssertUnmappedAsync(HttpMethod.Get, "/scalar");
        await AssertUnmappedAsync(HttpMethod.Get, "/metrics");
        edge.Requests.ShouldBeEmpty();
        edge.TokenExchanges.ShouldBe(0);

        async Task AssertUnmappedAsync(HttpMethod method, string path)
        {
            using var request = AdminEdgeHarness.Request(method, path, token);
            using var response = await edge.Client.SendAsync(request, ct);
            response.StatusCode.ShouldBeOneOf(HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed);
        }
    }

    private static void AssertInventory(AdminEdgeHarness edge, JsonElement[] documented, Dictionary<string, string> permissions)
    {
        var proxy = edge.Services.GetRequiredService<IProxyConfigProvider>().GetConfig();
        var contract = documented.Where(static route => IsEdge(route, "admin")).ToArray();
        contract.Length.ShouldBe(8);
        permissions.Count.ShouldBe(8);
        proxy.Routes.Count.ShouldBe(8);
        var cluster = proxy.Clusters.Single();
        cluster.ClusterId.ShouldBe("orders-v1");
        cluster.Destinations.ShouldNotBeNull().Values.Single().Address.ShouldBe(edge.OrdersAddress.AbsoluteUri);
        foreach (var route in contract)
        {
            var id = route.GetProperty("operationId").GetString().ShouldNotBeNull();
            var match = proxy.Routes.Single(candidate => string.Equals(candidate.RouteId, id, StringComparison.Ordinal));
            var expected = AdminStaffRoutes.All.Single(candidate => string.Equals(candidate.Id, id, StringComparison.Ordinal));
            match.Match.Path.ShouldBe(route.GetProperty("path").GetString());
            match.Match.Methods.ShouldNotBeNull().Single().ShouldBe(route.GetProperty("method").GetString());
            match.ClusterId.ShouldBe(route.GetProperty("clusterId").GetString());
            match.AuthorizationPolicy.ShouldBe(expected.Policy);
            permissions[id].ShouldBe(expected.Permission);
            match.Match.Path.ShouldBe(expected.Template);
            match.Match.Methods.ShouldNotBeNull().Single().ShouldBe(expected.Method.Method);
        }
    }

    private static Dictionary<string, string> ReadPermissions(string yaml)
    {
        const string operation = "operationId:";
        const string permission = "x-required-permission:";
        var permissions = new Dictionary<string, string>(StringComparer.Ordinal);
        var id = string.Empty;
        using var lines = new StringReader(yaml);
        while (lines.ReadLine() is { } line)
        {
            var text = line.AsSpan().Trim();
            if (text.StartsWith(operation, StringComparison.Ordinal))
            {
                id = text[operation.Length..].Trim().ToString();
            }
            else if (text.StartsWith(permission, StringComparison.Ordinal))
            {
                id.ShouldNotBeNullOrWhiteSpace("an OpenAPI permission must belong to an operation");
                permissions.Add(id, text[permission.Length..].Trim().ToString());
            }
        }

        return permissions;
    }

    private static bool IsEdge(JsonElement route, string edge) =>
        string.Equals(route.GetProperty("edge").GetString(), edge, StringComparison.Ordinal);

    private static void AddCallerHeaders(HttpRequestMessage request)
    {
        _ = request.Headers.TryAddWithoutValidation("Accept", "application/json");
        _ = request.Headers.TryAddWithoutValidation(CorrelationHeader, "corr-1");
        _ = request.Headers.TryAddWithoutValidation("traceparent", TraceParent);
        _ = request.Headers.TryAddWithoutValidation("tracestate", "vendor=value");
        foreach (var (header, value) in HostileHeaders)
        {
            request.Headers.TryAddWithoutValidation(header, value).ShouldBeTrue(header);
        }

        request.Headers.Host = CommerceEdgeTls.AlternateHost;
    }

    private static void AssertForwardedRequest(IRequestMessage forwarded, AdminStaffRoutes.StaffRoute route, string target)
    {
        forwarded.Method.ShouldBe(route.Method.Method, StringComparer.Ordinal, route.Id);
        new Uri(forwarded.AbsoluteUrl).PathAndQuery.ShouldBe(target, route.Id);
        (forwarded.BodyAsBytes ?? []).ShouldBe(route.Body is null ? [] : Encoding.UTF8.GetBytes(route.Body), route.Id);
    }

    private static string[] ResourceRoles(JsonWebToken token, string resource)
    {
        return token.TryGetPayloadValue<JsonElement>("resource_access", out var access) && access.TryGetProperty(resource, out var claims)
            ? [.. claims.GetProperty("roles").EnumerateArray().Select(static role => role.GetString()!)]
            : [];
    }

    private async Task AssertAllRoutesDeniedAsync(AdminEdgeHarness edge, string? token, HttpStatusCode expected, CancellationToken ct)
    {
        var order = Guid.NewGuid();
        foreach (var route in AdminStaffRoutes.All)
        {
            using var request = AdminEdgeHarness.Request(route.Method, route.Path(keycloak.TenantOneId, order), token, route.Body);
            using var response = await edge.Client.SendAsync(request, ct);
            var code = expected == HttpStatusCode.Forbidden ? CommerceErrorCodes.Forbidden : CommerceErrorCodes.Unauthenticated;
            await AdminStaffRoutes.AssertProblemAsync(response, expected, code, ct);
        }

        edge.Requests.ShouldBeEmpty();
        edge.TokenExchanges.ShouldBe(0);
    }

    private JsonWebToken AssertDelegatedBearer(IRequestMessage forwarded, string ingressToken, string subject)
    {
        var authorization = AdminEdgeHarness.Header(forwarded, "Authorization").ShouldNotBeNull();
        authorization.ShouldStartWith("Bearer ");
        var token = authorization["Bearer ".Length..];
        string.Equals(token, ingressToken, StringComparison.Ordinal).ShouldBeFalse("the ingress bearer was forwarded");
        var delegated = new JsonWebToken(token);
        delegated.Issuer.ShouldBe(keycloak.Issuer.AbsoluteUri.TrimEnd('/'));
        delegated.Audiences.ShouldContain(CommerceAuth.OrdersHttpAudience, StringComparer.Ordinal);
        delegated.Audiences.ShouldNotContain(CommerceAuth.CommerceAdminGatewayAudience, StringComparer.Ordinal);
        delegated.Azp.ShouldBe(CommerceAuth.AdminEdgeClientId);
        delegated.Subject.ShouldBe(subject);
        delegated.TryGetPayloadValue<JsonElement>("organization", out _).ShouldBeFalse();
        if (delegated.TryGetPayloadValue<string>("scope", out var scope))
        {
            scope.ShouldNotContain("organization", Case.Sensitive);
        }

        return delegated;
    }
}
