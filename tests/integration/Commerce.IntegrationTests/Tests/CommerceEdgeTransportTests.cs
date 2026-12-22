using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Commerce.IntegrationTests.Gateway;
using Commerce.IntegrationTests.Infrastructure;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using SharedKernel.Core.MultiTenancy;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Composition;
using Xunit;
using AdminGatewayHostApi = Teck.Cloud.Commerce.AdminGateway.Host.AdminGatewayHost;
using CustomerGatewayHostApi = Teck.Cloud.Commerce.CustomerGateway.Host.CustomerGatewayHost;
using LicensingV2 = Teck.Cloud.Commerce.Licensing.V2;
using OrdersV2 = Teck.Cloud.Commerce.Orders.V2;

namespace Commerce.IntegrationTests.Tests;

#pragma warning disable MA0004, VSTHRD111 // xUnit test methods must not use ConfigureAwait(false).
#pragma warning disable SA1202, SA1204 // Fixture helpers group readable public behavior before private helpers.

/// <summary>
/// Proves the environment-bound edge transport decision, the frozen edge request allowlist and the
/// real admin and private service authorization boundaries in front of their handlers.
/// </summary>
/// <param name="keycloak">The shared disposable identity provider used for the real private hosts.</param>
[Collection(CommerceIntegrationSuite.Name)]
public sealed partial class CommerceEdgeTransportTests(CommerceKeycloakFixture keycloak)
{
    private const string CorrelationHeader = "X-Correlation-ID";
    private const string CorrelationPatternText = "^[A-Za-z0-9._-]{1,64}$";
    private const string TraceParent = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01";

    private static readonly string[] HostileHeaders =
    [
        "Cookie",
        "Proxy-Authorization",
        "X-Tenant-Id",
        "X-Actor-Id",
        "X-Actor",
        "X-Roles",
        "X-Role",
        "X-Organization",
        "X-Organization-Id",
        "X-Forwarded-For",
        "X-Forwarded-Host",
        "X-Forwarded-Proto",
        "X-Forwarded-Port",
        "Forwarded",
        "X-Real-IP",
        "X-Original-URL",
        "X-Rewrite-URL",
        "X-Custom-Header",
        "Idempotency-Key",
    ];

    private static readonly StaffRoute[] StaffRoutes =
    [
        new("listAdminCommerceOrders", "GET", "/v1/admin/commerce/tenants/{tenantId}/orders?limit=17&cursor=cursor-1", Body: null),
        new("getAdminCommerceOrder", "GET", "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}", Body: null),
        new(
            "decideAdminCommerceOrder",
            "POST",
            "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision",
            "{\"decision\":\"approve\",\"reason\":\"verified\",\"expectedRevision\":2}"),
        new(
            "recordAdminPlacementEvidence",
            "POST",
            "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence",
            "{\"placementId\":\"11111111-1111-4111-8111-111111111111\",\"evidenceReference\":\"evidence-1\",\"expectedRevision\":2}"),
    ];

    private readonly CommerceKeycloakFixture _keycloak = keycloak;

    private enum PrivateServiceAuthKind
    {
        Orders = 0,
        Licensing = 1,
    }

    [GeneratedRegex(CorrelationPatternText, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CorrelationPattern { get; }

    [GeneratedRegex("^[0-9a-f]{2}-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex TraceParentPattern { get; }

    /// <summary>Validated HTTPS and the isolated literal-loopback cleartext profile are accepted.</summary>
    /// <param name="environment">Host environment under test.</param>
    /// <param name="transport">Configured transport name; null selects the HTTPS default.</param>
    /// <param name="address">Configured Orders HTTP address.</param>
    [Theory]
    [InlineData("Production", null, "https://orders.internal.example")]
    [InlineData("Production", "Https", "https://orders.internal.example:8443")]
    [InlineData("Staging", "AmbientMesh", "https://orders.internal.example")]
    [InlineData("Testing", "IsolatedDevelopment", "http://127.0.0.1:15080")]
    [InlineData("Development", "IsolatedDevelopment", "http://[::1]:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "https://orders.internal.example")]
    public void GatewayOptionsAcceptsValidatedProfiles(string environment, string? transport, string address)
    {
        var options = CommerceGatewayOptions.Load(
            TransportConfiguration(transport, address),
            new TestHostEnvironment(environment));

        options.OrdersHttpAddress.ShouldBe(new Uri(address));
        options.Transport.ShouldBe(
            transport is null
                ? SharedKernel.Infrastructure.Auth.IdentityTransport.Https
                : Enum.Parse<SharedKernel.Infrastructure.Auth.IdentityTransport>(transport, ignoreCase: true));
    }

    /// <summary>Cleartext off loopback, DNS aliases, missing ports, disallowed environments and unknown values fail startup.</summary>
    /// <param name="environment">Host environment under test.</param>
    /// <param name="transport">Configured transport name; null selects the HTTPS default.</param>
    /// <param name="address">Configured Orders HTTP address.</param>
    [Theory]
    [InlineData("Testing", "Https", "http://127.0.0.1:15080")]
    [InlineData("Testing", "AmbientMesh", "http://127.0.0.1:15080")]
    [InlineData("Production", "IsolatedDevelopment", "http://127.0.0.1:15080")]
    [InlineData("Staging", "IsolatedDevelopment", "http://127.0.0.1:15080")]
    [InlineData("Production", "IsolatedDevelopment", "https://orders.internal.example")]
    [InlineData("Testing", "IsolatedDevelopment", "http://localhost:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://orders.internal.example:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://0.0.0.0:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://127.0.0.2:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://127.0.0.1")]
    [InlineData("Testing", "IsolatedDevelopment", "http://[::1]")]
    [InlineData("Testing", "IsolatedDevelopment", "https://user@127.0.0.1:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "https://127.0.0.1:15080/path")]
    [InlineData("Testing", "IsolatedDevelopment", "https://127.0.0.1:15080?query=1")]
    [InlineData("Testing", "IsolatedDevelopment", "https://127.0.0.1:15080#fragment")]
    [InlineData("Testing", "IsolatedDevelopment", "ftp://127.0.0.1:15080")]
    [InlineData("Testing", "Cleartext", "https://orders.internal.example")]
    [InlineData("Production", null, null)]
    public void GatewayOptionsRejectsUnsafeProfiles(string environment, string? transport, string? address)
    {
        _ = Should.Throw<InvalidOperationException>(() =>
            _ = CommerceGatewayOptions.Load(
                TransportConfiguration(transport, address),
                new TestHostEnvironment(environment)));
    }

    /// <summary>A real edge host refuses unsafe transport composition before any listener starts.</summary>
    /// <param name="environment">Host environment under test.</param>
    /// <param name="transport">Configured transport name.</param>
    /// <param name="address">Configured Orders HTTP address.</param>
    [Theory]
    [InlineData("Production", "IsolatedDevelopment", "http://127.0.0.1:15080")]
    [InlineData("Testing", "Https", "http://127.0.0.1:15080")]
    [InlineData("Testing", "AmbientMesh", "http://127.0.0.1:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://localhost:15080")]
    [InlineData("Testing", "IsolatedDevelopment", "http://127.0.0.1")]
    public void AdminHostRejectsUnsafeTransportDuringComposition(string environment, string transport, string address)
    {
        _ = Should.Throw<InvalidOperationException>(() =>
            _ = AdminGatewayHostApi.Build(HostArguments(environment, transport, address)));
    }

    /// <summary>The isolated downstream profile does not allow cleartext edge ingress.</summary>
    /// <returns>The startup rejection assertion task.</returns>
    [Fact]
    public async Task AdminEdgeRejectsCleartextIngressInIsolatedProfile()
    {
        var arguments = HostArguments("Testing", "IsolatedDevelopment", "http://127.0.0.1:15080");
        arguments[1] = "--urls=http://127.0.0.1:0";
        await using var application = AdminGatewayHostApi.Build(arguments);
        var cancellationToken = TestContext.Current.CancellationToken;
        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => application.StartAsync(cancellationToken)).ConfigureAwait(true);
        error.Message.ShouldContain("absolute HTTPS origins", Case.Sensitive);
    }

    /// <summary>Effective Kestrel listeners must match the single public HTTPS boundary.</summary>
    /// <param name="alternateHttps">Whether to configure two HTTPS listeners rather than one cleartext listener.</param>
    /// <returns>The startup rejection assertion task.</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdminEdgeRejectsDisallowedEffectiveBindings(bool alternateHttps)
    {
        var arguments = HostArguments("Testing", "IsolatedDevelopment", "http://127.0.0.1:15080");
        var application = AdminGatewayHostApi.Build(arguments, builder =>
        {
            CommerceEdgeTls.Configure(builder);
            _ = builder.WebHost.ConfigureKestrel(options =>
            {
                if (alternateHttps)
                {
                    options.Listen(IPAddress.Loopback, 0, static listen => _ = listen.UseHttps());
                    options.Listen(IPAddress.Loopback, 0, static listen => _ = listen.UseHttps());
                }
                else
                {
                    options.Listen(IPAddress.Loopback, 0);
                }
            });
        });
        await using var applicationLifetime = application.ConfigureAwait(true);
        var ct = TestContext.Current.CancellationToken;
        var error = await Should.ThrowAsync<InvalidOperationException>(() => application.StartAsync(ct)).ConfigureAwait(true);
        error.Message.ShouldContain(alternateHttps ? "exactly one effective HTTPS listener" : "absolute HTTPS origins", Case.Sensitive);
    }

    /// <summary>A rejected listener reload leaves the named HTTPS origin and its authorized route available.</summary>
    /// <returns>The live listener and forwarding assertions.</returns>
    [Fact]
    public async Task AdminEdgeKeepsValidatedHttpsListenerAfterInvalidReload()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var identity = await FakeCommerceIdentityService.StartAsync(ct).ConfigureAwait(true);
        await using var upstream = await FakeOrdersUpstream.StartAsync(ct).ConfigureAwait(true);
        const string endpoint = "Kestrel:Endpoints:Commerce:Url";
        var listener = new MemoryConfigurationOverrides();
        await using var edge = await AdminEdgeHarness.StartAsync(identity, upstream, ct, listener.Configure).ConfigureAwait(true);
        var token = AdminIngressToken(identity, kind: null);
        var tenant = Guid.NewGuid();
        var order = Guid.NewGuid();
        await AssertNamedRouteAsync().ConfigureAwait(true);

        listener.Configuration[endpoint] = "http://127.0.0.1:0";
        listener.Configuration["urls"] = "http://127.0.0.1:0";
        listener.Configuration.Reload();
        await AssertNamedRouteAsync().ConfigureAwait(true);
        edge.EffectiveAddress.ShouldBe(edge.Address);
        identity.Exchanges.Count.ShouldBe(2);
        upstream.Requests.Count.ShouldBe(2);

        async Task AssertNamedRouteAsync()
        {
            using var request = CreateStaffRequest(StaffRoutes[0], token, tenant, order);
            request.Headers.Host = CommerceEdgeTls.LoopbackHost;
            request.Headers.ConnectionClose = true;
            using var response = await edge.Client.SendAsync(request, ct).ConfigureAwait(true);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    /// <summary>A real edge host composes the accepted Testing isolated literal-loopback profile.</summary>
    /// <returns>The composition assertion task.</returns>
    [Fact]
    public async Task AdminHostComposesAcceptedIsolatedLoopbackProfile()
    {
        var address = new Uri("http://127.0.0.1:1");
        var application = AdminGatewayHostApi.Build(HostArguments("Testing", "IsolatedDevelopment", address.AbsoluteUri));
        try
        {
            application.Services.GetRequiredService<CommerceGatewayOptions>().OrdersHttpAddress.ShouldBe(address);
        }
        finally
        {
            await application.DisposeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Wrong ingress audience, authorized party and extra protected audiences do no exchange or forwarding on any staff route.</summary>
    /// <param name="kind">Invalid ingress component under test.</param>
    /// <returns>The rejection assertion task.</returns>
    [Theory]
    [InlineData("audience")]
    [InlineData("azp")]
    [InlineData("extra-audience")]
    public async Task AdminEdgeRejectsInvalidIngressBeforeBackendContact(string kind)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var identity = await FakeCommerceIdentityService.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var upstream = await FakeOrdersUpstream.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, upstream, cancellationToken).ConfigureAwait(true);
        var tenantId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var token = AdminIngressToken(identity, kind);

        foreach (var route in StaffRoutes)
        {
            using var request = CreateStaffRequest(route, token, tenantId, orderId);
            using var response = await edge.Client.SendAsync(request, cancellationToken).ConfigureAwait(true);
            var problem = await ReadProblemAsync(response, cancellationToken).ConfigureAwait(true);
            problem.Status.ShouldBe(HttpStatusCode.Unauthorized, route.RouteId);
            problem.Code.ShouldBe(CommerceErrorCodes.Unauthenticated, route.RouteId);
        }

        identity.Exchanges.ShouldBeEmpty("no token exchange may run for invalid ingress identity");
        upstream.Requests.ShouldBeEmpty("no request may reach Orders for invalid ingress identity");
    }

    /// <summary>A contract-valid staff token is exchanged once per route and reaches the fake Orders backend exactly once.</summary>
    /// <returns>The valid staff forwarding assertion task.</returns>
    [Fact]
    public async Task AdminEdgeForwardsValidStaffOncePerRoute()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var identity = await FakeCommerceIdentityService.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var upstream = await FakeOrdersUpstream.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, upstream, cancellationToken).ConfigureAwait(true);
        var token = AdminIngressToken(identity, kind: null);
        var tenantId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        foreach (var route in StaffRoutes)
        {
            using var request = CreateStaffRequest(route, token, tenantId, orderId);
            using var response = await edge.Client.SendAsync(request, cancellationToken).ConfigureAwait(true);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, route.RouteId);
            response.Content.Headers.ContentType?.MediaType.ShouldBe("application/json", route.RouteId);
        }

        identity.Exchanges.Count.ShouldBe(StaffRoutes.Length);
        upstream.Requests.Count.ShouldBe(StaffRoutes.Length);
        for (var index = 0; index < StaffRoutes.Length; index++)
        {
            upstream.Requests[index].Method.ShouldBe(StaffRoutes[index].Method);
        }
    }

    /// <summary>Every staff route forwards only the delegated bearer, Accept, body Content-Type and validated telemetry headers.</summary>
    /// <returns>The header allowlist assertion task.</returns>
    [Fact]
    public async Task AdminEdgeForwardsOnlyAllowlistedRequestHeadersAndRawRequestData()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var identity = await FakeCommerceIdentityService.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var upstream = await FakeOrdersUpstream.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, upstream, cancellationToken).ConfigureAwait(true);
        var token = AdminIngressToken(identity, kind: null);
        var tenantId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        foreach (var route in StaffRoutes)
        {
            using var request = CreateStaffRequest(route, token, tenantId, orderId);
            AddCallerHeaders(request);
            using var response = await edge.Client.SendAsync(request, cancellationToken).ConfigureAwait(true);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, route.RouteId);

            var forwarded = upstream.Requests[^1];
            var delegatedToken = identity.Exchanges[^1].AccessToken;
            var expandedPath = ExpandPath(route.Path, tenantId, orderId);
            forwarded.Method.ShouldBe(route.Method, route.RouteId);
            forwarded.Path.ShouldBe(PathOf(expandedPath), route.RouteId);
            forwarded.QueryString.ShouldBe(QueryOf(expandedPath), route.RouteId);
            forwarded.Body.ShouldBe(route.Body ?? string.Empty, route.RouteId);
            forwarded.Header("Authorization").ShouldBe("Bearer " + delegatedToken);
            delegatedToken.ShouldNotBe(token, StringComparer.Ordinal);
            forwarded.Header("Accept").ShouldBe("application/json", route.RouteId);
            forwarded.Header(CorrelationHeader).ShouldBe("corr-1", route.RouteId);
            var forwardedTraceParent = forwarded.Header("traceparent").ShouldNotBeNull(route.RouteId);
            TraceParentPattern.IsMatch(forwardedTraceParent).ShouldBeTrue(route.RouteId);
            forwarded.Header("tracestate").ShouldBe("vendor=value", route.RouteId);
            forwarded.Host.ShouldBe(upstream.Address.Authority, route.RouteId);
            forwarded.Header("Host").ShouldBe(upstream.Address.Authority, route.RouteId);
            if (route.Body is null)
            {
                forwarded.Header("Content-Type").ShouldBeNull(route.RouteId);
            }
            else
            {
                forwarded.Header("Content-Type").ShouldStartWith("application/json");
            }

            foreach (var hostile in HostileHeaders)
            {
                forwarded.Header(hostile).ShouldBeNull(route.RouteId + " must not forward " + hostile);
            }
        }
    }

    /// <summary>An invalid correlation identifier is replaced with a fresh valid value before forwarding.</summary>
    /// <returns>The correlation assertion task.</returns>
    [Fact]
    public async Task AdminEdgeReplacesInvalidCorrelationId()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var identity = await FakeCommerceIdentityService.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var upstream = await FakeOrdersUpstream.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var edge = await AdminEdgeHarness.StartAsync(identity, upstream, cancellationToken).ConfigureAwait(true);
        using var request = CreateStaffRequest(StaffRoutes[0], AdminIngressToken(identity, kind: null), Guid.NewGuid(), Guid.NewGuid());
        _ = request.Headers.TryAddWithoutValidation(CorrelationHeader, "bad value!");

        using var response = await edge.Client.SendAsync(request, cancellationToken).ConfigureAwait(true);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var correlation = upstream.Requests.Single().Header(CorrelationHeader).ShouldNotBeNull();
        correlation.ShouldNotBe("bad value!", StringComparer.Ordinal);
        CorrelationPattern.IsMatch(correlation).ShouldBeTrue();
    }

    /// <summary>The customer create route forwards the raw body and a validated UUID idempotency key with only allowed headers.</summary>
    /// <returns>The customer create forwarding assertion task.</returns>
    [Fact]
    public async Task CustomerEdgeForwardsCreateBodyAndValidatedIdempotencyKey()
    {
        const string Body = "{\"basketRevision\":7}";
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var identity = await FakeCommerceIdentityService.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var upstream = await FakeOrdersUpstream.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var edge = await CustomerEdgeHarness.StartAsync(identity, upstream, cancellationToken).ConfigureAwait(true);
        var token = CustomerIngressToken(identity, Guid.NewGuid());
        var idempotencyKey = Guid.NewGuid().ToString("D");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/commerce/orders")
        {
            Content = new StringContent(Body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        AddCallerHeaders(request);

        using var response = await edge.Client.SendAsync(request, cancellationToken).ConfigureAwait(true);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/json");
        var forwarded = upstream.Requests.ShouldHaveSingleItem();
        forwarded.Method.ShouldBe("POST");
        forwarded.Path.ShouldBe("/v1/commerce/orders");
        forwarded.QueryString.ShouldBeEmpty();
        forwarded.Body.ShouldBe(Body);
        forwarded.Header("Idempotency-Key").ShouldBe(idempotencyKey);
        forwarded.Header("Content-Type").ShouldStartWith("application/json");
        forwarded.Header("Authorization").ShouldBe("Bearer " + identity.Exchanges.Single().AccessToken);
        identity.Exchanges.Single().AccessToken.ShouldNotBe(token, StringComparer.Ordinal);
        foreach (var hostile in HostileHeaders)
        {
            if (string.Equals(hostile, "Idempotency-Key", StringComparison.Ordinal))
            {
                continue;
            }

            forwarded.Header(hostile).ShouldBeNull("createCommerceOrder must not forward " + hostile);
        }
    }

    /// <summary>A missing or malformed idempotency key is rejected before exchange or forwarding on the create route.</summary>
    /// <param name="idempotencyKey">Key value to submit, or null to omit it.</param>
    /// <returns>The idempotency rejection assertion task.</returns>
    [Theory]
    [InlineData(null)]
    [InlineData("not-a-uuid")]
    [InlineData("11111111-1111-4111-8111-11111111111Z")]
    public async Task CustomerEdgeRejectsInvalidIdempotencyKeyBeforeExchange(string? idempotencyKey)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var identity = await FakeCommerceIdentityService.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var upstream = await FakeOrdersUpstream.StartAsync(cancellationToken).ConfigureAwait(true);
        await using var edge = await CustomerEdgeHarness.StartAsync(identity, upstream, cancellationToken).ConfigureAwait(true);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/commerce/orders")
        {
            Content = new StringContent("{\"basketRevision\":7}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CustomerIngressToken(identity, Guid.NewGuid()));
        if (idempotencyKey is not null)
        {
            _ = request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        using var response = await edge.Client.SendAsync(request, cancellationToken).ConfigureAwait(true);
        var problem = await ReadProblemAsync(response, cancellationToken).ConfigureAwait(true);
        problem.Status.ShouldBe(HttpStatusCode.BadRequest);
        problem.Code.ShouldBe(CommerceErrorCodes.InvalidRequest);
        identity.Exchanges.ShouldBeEmpty();
        upstream.Requests.ShouldBeEmpty();
    }

    /// <summary>The three real private RPCs reject wrong audience, authorized party and binding metadata before handler work.</summary>
    /// <returns>The private boundary assertion task.</returns>
    [Fact]
    public async Task PrivateRpcsRejectWrongIdentityAndBindingBeforeWork()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await CommerceStack.StartDependenciesAsync(_keycloak, cancellationToken).ConfigureAwait(true);
        await stack.ProvisionStoresAsync(cancellationToken).ConfigureAwait(true);
        var orders = await CommerceRuntimeStore.CreateAsync(stack.Postgres.Orders, cancellationToken).ConfigureAwait(true);
        var licensing = await CommerceRuntimeStore.CreateAsync(stack.Postgres.Licensing, cancellationToken).ConfigureAwait(true);
        await stack.StartOrdersHostAsync(cancellationToken, orders.Connection).ConfigureAwait(true);
        await stack.StartLicensingHostAsync(cancellationToken, licensing.Connection).ConfigureAwait(true);
        await orders.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        await licensing.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        await stack.Orders.RestartAsync(cancellationToken).ConfigureAwait(true);
        await stack.Licensing.RestartAsync(cancellationToken).ConfigureAwait(true);
        await orders.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        await licensing.AssertUnchangedAsync(cancellationToken).ConfigureAwait(true);
        var tenant = _keycloak.TenantOneId;
        var otherTenant = _keycloak.TenantTwoId;
        var orderId = Guid.NewGuid();
        var subscriptionId = Guid.NewGuid();

        await AssertOrdersPrivateBoundaryAsync(stack, tenant, otherTenant, orderId, subscriptionId, cancellationToken).ConfigureAwait(true);
        await AssertLicensingPrivateBoundaryAsync(stack, tenant, otherTenant, orderId, subscriptionId, cancellationToken).ConfigureAwait(true);
    }

#pragma warning disable MA0051 // The three private RPC boundary sequences read as one ordered acceptance proof.
    /// <summary>The real private scheme composition denies wrong audience and authorized party before the recording handlers.</summary>
    /// <returns>The private scheme authorization assertion task.</returns>
    [Fact]
    public async Task PrivateSchemesRejectWrongAudienceAndAuthorizedPartyBeforeHandler()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var identity = await FakeCommerceIdentityService.StartAsync(cancellationToken).ConfigureAwait(true);
        var tenant = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var subscriptionId = Guid.NewGuid();
        await using var orders = await PrivateServiceAuthHarness.StartAsync(
            PrivateServiceAuthKind.Orders,
            identity,
            tenant,
            cancellationToken).ConfigureAwait(true);
        using var ordersChannel = GrpcChannel.ForAddress(orders.Address);
        var ordersClient = new OrdersV2.Orders.OrdersClient(ordersChannel);
        var ordersRequest = new OrdersV2.CheckCurrentEntitlementRequest
        {
            TenantId = tenant.ToString("D"),
            OrderId = orderId.ToString("D"),
            SubscriptionId = subscriptionId.ToString("D"),
            DesiredRevision = 1,
        };
        var validOrders = identity.MintAccessToken(
            "licensing-subject",
            [CommerceAuth.OrdersGrpcAudience],
            CommerceAuth.LicensingWorkloadClientId,
            CommerceAuth.OrdersGrpcAudience,
            [CommerceAuth.EntitlementCheckPermission]);
        var validOrdersResponse = await ordersClient.CheckCurrentEntitlementAsync(
            ordersRequest,
            CommerceFlow.BindingHeaders(validOrders, tenant, orderId, subscriptionId, 1),
            cancellationToken: cancellationToken).ConfigureAwait(true);
        validOrdersResponse.Eligible.ShouldBeFalse();
        orders.Recorder.Count("CheckCurrentEntitlement").ShouldBe(1);

        var wrongOrdersAudience = identity.MintAccessToken(
            "orders-subject",
            [CommerceAuth.LicensingGrpcAudience],
            CommerceAuth.OrdersWorkloadClientId,
            CommerceAuth.OrdersGrpcAudience,
            [CommerceAuth.EntitlementCheckPermission]);
        await AssertRpcStatusAsync(
            StatusCode.Unauthenticated,
            async () =>
            {
                _ = await ordersClient.CheckCurrentEntitlementAsync(
                    ordersRequest,
                    CommerceFlow.BindingHeaders(wrongOrdersAudience, tenant, orderId, subscriptionId, 1),
                    cancellationToken: cancellationToken).ResponseAsync.ConfigureAwait(false);
            }).ConfigureAwait(true);
        orders.Recorder.Count("CheckCurrentEntitlement").ShouldBe(1);

        var wrongOrdersParty = identity.MintAccessToken(
            "orders-subject",
            [CommerceAuth.OrdersGrpcAudience],
            CommerceAuth.OrdersWorkloadClientId,
            CommerceAuth.OrdersGrpcAudience,
            [CommerceAuth.EntitlementCheckPermission]);
        await AssertRpcStatusAsync(
            StatusCode.PermissionDenied,
            async () =>
            {
                _ = await ordersClient.CheckCurrentEntitlementAsync(
                    ordersRequest,
                    CommerceFlow.BindingHeaders(wrongOrdersParty, tenant, orderId, subscriptionId, 1),
                    cancellationToken: cancellationToken).ResponseAsync.ConfigureAwait(false);
            }).ConfigureAwait(true);
        orders.Recorder.Count("CheckCurrentEntitlement").ShouldBe(1);

        await using var licensing = await PrivateServiceAuthHarness.StartAsync(
            PrivateServiceAuthKind.Licensing,
            identity,
            tenant,
            cancellationToken).ConfigureAwait(true);
        using var licensingChannel = GrpcChannel.ForAddress(licensing.Address);
        var licensingClient = new LicensingV2.Licensing.LicensingClient(licensingChannel);
        var getRequest = new LicensingV2.GetCurrentLicenseRequest
        {
            TenantId = tenant.ToString("D"),
            OrderId = orderId.ToString("D"),
            SubscriptionId = subscriptionId.ToString("D"),
            DesiredRevision = 1,
        };
        var verifyRequest = new LicensingV2.VerifyLicenseRequest
        {
            Document = "fixture-document",
            ExpectedTenantId = tenant.ToString("D"),
            ExpectedSubscriptionId = subscriptionId.ToString("D"),
        };
        var validLicensing = identity.MintAccessToken(
            "orders-subject",
            [CommerceAuth.LicensingGrpcAudience],
            CommerceAuth.OrdersWorkloadClientId,
            CommerceAuth.LicensingGrpcAudience,
            [CommerceAuth.LicenseReadPermission, CommerceAuth.LicenseVerifyPermission]);
        _ = await licensingClient.GetCurrentLicenseAsync(
            getRequest,
            CommerceFlow.BindingHeaders(validLicensing, tenant, orderId, subscriptionId, 1),
            cancellationToken: cancellationToken).ConfigureAwait(true);
        _ = await licensingClient.VerifyLicenseAsync(
            verifyRequest,
            CommerceFlow.BindingHeaders(validLicensing, tenant, orderId, subscriptionId, 1),
            cancellationToken: cancellationToken).ConfigureAwait(true);
        licensing.Recorder.Count("GetCurrentLicense").ShouldBe(1);
        licensing.Recorder.Count("VerifyLicense").ShouldBe(1);

        var wrongLicensingAudience = identity.MintAccessToken(
            "orders-subject",
            [CommerceAuth.OrdersGrpcAudience],
            CommerceAuth.OrdersWorkloadClientId,
            CommerceAuth.LicensingGrpcAudience,
            [CommerceAuth.LicenseReadPermission, CommerceAuth.LicenseVerifyPermission]);
        await AssertBothLicensingRpcsAsync(
            licensingClient,
            getRequest,
            verifyRequest,
            wrongLicensingAudience,
            tenant,
            orderId,
            subscriptionId,
            StatusCode.Unauthenticated,
            cancellationToken).ConfigureAwait(true);
        licensing.Recorder.Count("GetCurrentLicense").ShouldBe(1);
        licensing.Recorder.Count("VerifyLicense").ShouldBe(1);

        var wrongLicensingParty = identity.MintAccessToken(
            "licensing-subject",
            [CommerceAuth.LicensingGrpcAudience],
            CommerceAuth.LicensingWorkloadClientId,
            CommerceAuth.LicensingGrpcAudience,
            [CommerceAuth.LicenseReadPermission, CommerceAuth.LicenseVerifyPermission]);
        await AssertBothLicensingRpcsAsync(
            licensingClient,
            getRequest,
            verifyRequest,
            wrongLicensingParty,
            tenant,
            orderId,
            subscriptionId,
            StatusCode.PermissionDenied,
            cancellationToken).ConfigureAwait(true);
        licensing.Recorder.Count("GetCurrentLicense").ShouldBe(1);
        licensing.Recorder.Count("VerifyLicense").ShouldBe(1);
    }
#pragma warning restore MA0051

    private async Task AssertOrdersPrivateBoundaryAsync(
        CommerceStack stack,
        Guid tenant,
        Guid otherTenant,
        Guid orderId,
        Guid subscriptionId,
        CancellationToken cancellationToken)
    {
        using var channel = CommerceFlow.OrdersChannel(stack);
        var client = new OrdersV2.Orders.OrdersClient(channel);
        var request = new OrdersV2.CheckCurrentEntitlementRequest
        {
            TenantId = tenant.ToString("D"),
            OrderId = orderId.ToString("D"),
            SubscriptionId = subscriptionId.ToString("D"),
            DesiredRevision = 1,
        };
        var wrongAudience = await _keycloak.StaffTokenAsync(_keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        await AssertRpcStatusAsync(
            StatusCode.Unauthenticated,
            async () =>
            {
                _ = await client.CheckCurrentEntitlementAsync(
                    request,
                    CommerceFlow.BindingHeaders(wrongAudience, tenant, orderId, subscriptionId, 1),
                    cancellationToken: cancellationToken).ResponseAsync.ConfigureAwait(false);
            }).ConfigureAwait(true);

        var valid = await CommerceFlow.LicensingWorkloadTokenAsync(_keycloak, cancellationToken).ConfigureAwait(true);
        await AssertBindingRejectedAsync(
            async () =>
            {
                _ = await client.CheckCurrentEntitlementAsync(
                    request,
                    CommerceFlow.BindingHeaders(valid, otherTenant, orderId, subscriptionId, 1),
                    cancellationToken: cancellationToken).ResponseAsync.ConfigureAwait(false);
            }).ConfigureAwait(true);
    }

    private async Task AssertLicensingPrivateBoundaryAsync(
        CommerceStack stack,
        Guid tenant,
        Guid otherTenant,
        Guid orderId,
        Guid subscriptionId,
        CancellationToken cancellationToken)
    {
        using var channel = CommerceFlow.LicensingChannel(stack);
        var client = new LicensingV2.Licensing.LicensingClient(channel);
        var getRequest = new LicensingV2.GetCurrentLicenseRequest
        {
            TenantId = tenant.ToString("D"),
            OrderId = orderId.ToString("D"),
            SubscriptionId = subscriptionId.ToString("D"),
            DesiredRevision = 1,
        };
        var verifyRequest = new LicensingV2.VerifyLicenseRequest
        {
            Document = "fixture-document",
            ExpectedTenantId = tenant.ToString("D"),
            ExpectedSubscriptionId = subscriptionId.ToString("D"),
        };
        var wrongAudience = await _keycloak.StaffTokenAsync(_keycloak.StaffFull, cancellationToken).ConfigureAwait(true);
        await AssertBothLicensingRpcsAsync(
            client,
            getRequest,
            verifyRequest,
            wrongAudience,
            tenant,
            orderId,
            subscriptionId,
            StatusCode.Unauthenticated,
            cancellationToken).ConfigureAwait(true);

        var valid = await CommerceFlow.WorkloadTokenAsync(_keycloak, cancellationToken).ConfigureAwait(true);
        await AssertBothLicensingBindingsRejectedAsync(
            client,
            getRequest,
            verifyRequest,
            valid,
            otherTenant,
            orderId,
            subscriptionId,
            cancellationToken).ConfigureAwait(true);
    }

    private static async Task AssertBothLicensingRpcsAsync(
        LicensingV2.Licensing.LicensingClient client,
        LicensingV2.GetCurrentLicenseRequest getRequest,
        LicensingV2.VerifyLicenseRequest verifyRequest,
        string token,
        Guid tenant,
        Guid orderId,
        Guid subscriptionId,
        StatusCode expected,
        CancellationToken cancellationToken)
    {
        await AssertRpcStatusAsync(
            expected,
            async () =>
            {
                _ = await client.GetCurrentLicenseAsync(
                    getRequest,
                    CommerceFlow.BindingHeaders(token, tenant, orderId, subscriptionId, 1),
                    cancellationToken: cancellationToken).ResponseAsync.ConfigureAwait(false);
            }).ConfigureAwait(true);
        await AssertRpcStatusAsync(
            expected,
            async () =>
            {
                _ = await client.VerifyLicenseAsync(
                    verifyRequest,
                    CommerceFlow.BindingHeaders(token, tenant, orderId, subscriptionId, 1),
                    cancellationToken: cancellationToken).ResponseAsync.ConfigureAwait(false);
            }).ConfigureAwait(true);
    }

    private static async Task AssertBothLicensingBindingsRejectedAsync(
        LicensingV2.Licensing.LicensingClient client,
        LicensingV2.GetCurrentLicenseRequest getRequest,
        LicensingV2.VerifyLicenseRequest verifyRequest,
        string token,
        Guid tenant,
        Guid orderId,
        Guid subscriptionId,
        CancellationToken cancellationToken)
    {
        await AssertBindingRejectedAsync(
            async () =>
            {
                _ = await client.GetCurrentLicenseAsync(
                    getRequest,
                    CommerceFlow.BindingHeaders(token, tenant, orderId, subscriptionId, 1),
                    cancellationToken: cancellationToken).ResponseAsync.ConfigureAwait(false);
            }).ConfigureAwait(true);
        await AssertBindingRejectedAsync(
            async () =>
            {
                _ = await client.VerifyLicenseAsync(
                    verifyRequest,
                    CommerceFlow.BindingHeaders(token, tenant, orderId, subscriptionId, 1),
                    cancellationToken: cancellationToken).ResponseAsync.ConfigureAwait(false);
            }).ConfigureAwait(true);
    }

    private static async Task AssertRpcStatusAsync(StatusCode expected, Func<Task> call)
    {
        var error = await Should.ThrowAsync<RpcException>(call).ConfigureAwait(true);
        error.StatusCode.ShouldBe(expected);
    }

    private static async Task AssertBindingRejectedAsync(Func<Task> call)
    {
        var error = await Should.ThrowAsync<RpcException>(call).ConfigureAwait(true);
        error.StatusCode.ShouldBe(StatusCode.InvalidArgument);
        CommerceRpc.ReadErrorCode(error.StatusCode, error.Trailers).ShouldBe(CommerceErrorCodes.InvalidRequest);
    }

    private static string[] HostArguments(string environment, string transport, string address) =>
    [
        "--environment=" + environment,
        "--urls=https://127.0.0.1:0",
        "--Commerce:Transport=" + transport,
        "--Commerce:Orders:HttpAddress=" + address,
        "--Commerce:Identity:ServerUrl=http://127.0.0.1:1",
        "--Commerce:Identity:Realm=teck-local",
        "--Commerce:Identity:PublicIssuer=http://127.0.0.1:1/realms/teck-local",
        "--Commerce:Identity:Transport=IsolatedDevelopment",
        "--Commerce:Identity:TokenEndpoint=http://127.0.0.1:1/realms/teck-local/protocol/openid-connect/token",
        "--Commerce:Identity:ClientId=" + CommerceAuth.AdminGatewayClientId,
        "--Commerce:Identity:ClientSecret=fixture-edge-client-secret",
    ];

    private static IConfiguration TransportConfiguration(string? transport, string? address)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (transport is not null)
        {
            values["Commerce:Transport"] = transport;
        }

        if (address is not null)
        {
            values["Commerce:Orders:HttpAddress"] = address;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static string AdminIngressToken(FakeCommerceIdentityService identity, string? kind)
    {
        string[] audiences = kind switch
        {
            null => [CommerceAuth.CommerceAdminGatewayAudience],
            "audience" => [CommerceAuth.CommerceCustomerGatewayAudience],
            "extra-audience" => [CommerceAuth.CommerceAdminGatewayAudience, CommerceAuth.OrdersGrpcAudience],
            _ => [CommerceAuth.CommerceAdminGatewayAudience],
        };
        var authorizedParty = string.Equals(kind, "azp", StringComparison.Ordinal)
            ? "wrong-web-client"
            : "admin";
        return identity.MintAccessToken(
            "staff-subject",
            audiences,
            authorizedParty,
            CommerceAuth.CommerceAdminGatewayAudience,
            [CommerceAuth.OrdersReadPermission, CommerceAuth.OrdersDecidePermission, CommerceAuth.PlacementRecordPermission]);
    }

    private static string CustomerIngressToken(FakeCommerceIdentityService identity, Guid tenantId) =>
        identity.MintAccessToken(
            "customer-subject",
            [CommerceAuth.CommerceCustomerGatewayAudience],
            "storefront",
            CommerceAuth.CommerceCustomerGatewayAudience,
            [CommerceAuth.CustomerPermission],
            tenantId);

    private static HttpRequestMessage CreateStaffRequest(StaffRoute route, string token, Guid tenantId, Guid orderId)
    {
        var request = new HttpRequestMessage(new HttpMethod(route.Method), ExpandPath(route.Path, tenantId, orderId));
        if (route.Body is not null)
        {
            request.Content = new StringContent(route.Body, Encoding.UTF8, "application/json");
        }
        else
        {
            _ = request.Headers.TryAddWithoutValidation("Content-Type", "text/plain");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static void AddCallerHeaders(HttpRequestMessage request)
    {
        _ = request.Headers.TryAddWithoutValidation("Accept", "application/json");
        _ = request.Headers.TryAddWithoutValidation(CorrelationHeader, "corr-1");
        _ = request.Headers.TryAddWithoutValidation("traceparent", TraceParent);
        _ = request.Headers.TryAddWithoutValidation("tracestate", "vendor=value");
        _ = request.Headers.TryAddWithoutValidation("Cookie", "session=secret");
        _ = request.Headers.TryAddWithoutValidation("Proxy-Authorization", "Basic secret");
        _ = request.Headers.TryAddWithoutValidation("X-Tenant-Id", Guid.NewGuid().ToString("D"));
        _ = request.Headers.TryAddWithoutValidation("X-Actor-Id", "attacker");
        _ = request.Headers.TryAddWithoutValidation("X-Actor", "attacker");
        _ = request.Headers.TryAddWithoutValidation("X-Roles", CommerceAuth.OrdersReadPermission);
        _ = request.Headers.TryAddWithoutValidation("X-Role", CommerceAuth.OrdersReadPermission);
        _ = request.Headers.TryAddWithoutValidation("X-Organization", "attacker-org");
        _ = request.Headers.TryAddWithoutValidation("X-Organization-Id", Guid.NewGuid().ToString("D"));
        _ = request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.1");
        _ = request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example");
        _ = request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        _ = request.Headers.TryAddWithoutValidation("X-Forwarded-Port", "443");
        _ = request.Headers.TryAddWithoutValidation("Forwarded", "for=203.0.113.1");
        _ = request.Headers.TryAddWithoutValidation("X-Real-IP", "203.0.113.1");
        _ = request.Headers.TryAddWithoutValidation("X-Original-URL", "/admin");
        _ = request.Headers.TryAddWithoutValidation("X-Rewrite-URL", "/admin");
        _ = request.Headers.TryAddWithoutValidation("X-Custom-Header", "custom");
        request.Headers.Host = CommerceEdgeTls.AlternateHost;
    }

    private static string ExpandPath(string template, Guid tenantId, Guid orderId) => template
        .Replace("{tenantId}", tenantId.ToString("D"), StringComparison.Ordinal)
        .Replace("{orderId}", orderId.ToString("D"), StringComparison.Ordinal);

    private static string PathOf(string pathAndQuery)
    {
        var query = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        return query < 0 ? pathAndQuery : pathAndQuery[..query];
    }

    private static string QueryOf(string pathAndQuery)
    {
        var query = pathAndQuery.IndexOf('?', StringComparison.Ordinal);
        return query < 0 ? string.Empty : pathAndQuery[query..];
    }

    private static async Task<ProblemView> ReadProblemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return new ProblemView(
            response.StatusCode,
            document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    /// <summary>One staff route shape used by the edge acceptance tests.</summary>
    /// <param name="RouteId">The operation identifier.</param>
    /// <param name="Method">The exact HTTP method.</param>
    /// <param name="Path">The raw path and query template.</param>
    /// <param name="Body">The request body, or null for a read.</param>
    private sealed record StaffRoute(string RouteId, string Method, string Path, string? Body);

    private sealed record ProblemView(HttpStatusCode Status, string? Code);

    private sealed record RecordedExchange(string GrantType, string ClientId, string Audience, string Scope, string AccessToken);

    private sealed record RecordedUpstreamRequest(
        string Method,
        string Path,
        string QueryString,
        string Body,
        string Host,
        IReadOnlyDictionary<string, string> Headers)
    {
        internal string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    /// <summary>Minimal local OIDC metadata, JWKS and token exchange endpoint signed by one fixture realm key.</summary>
    private sealed class FakeCommerceIdentityService : IAsyncDisposable
    {
        private const string RealmName = "commerce-test";
        private const string KeyId = "commerce-test-key";
        private readonly WebApplication _application;
        private readonly RSA _signingKey = RSA.Create(2048);
        private readonly ConcurrentQueue<RecordedExchange> _exchanges = new();

        private FakeCommerceIdentityService(WebApplication application)
        {
            _application = application;
        }

        internal Uri BaseAddress { get; private set; } = null!;

        internal Uri Issuer => new(BaseAddress, "realms/" + RealmName);

        internal Uri TokenEndpoint => new(BaseAddress, "realms/" + RealmName + "/protocol/openid-connect/token");

        internal IReadOnlyList<RecordedExchange> Exchanges => [.. _exchanges];

        private string IssuerText => Issuer.AbsoluteUri.TrimEnd('/');

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            try
            {
                await CommerceFixtureCleanup.StopAndDisposeAsync(_application, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _signingKey.Dispose();
            }
        }

        internal static async Task<FakeCommerceIdentityService> StartAsync(CancellationToken cancellationToken)
        {
            var builder = WebApplication.CreateSlimBuilder();
            _ = builder.WebHost.ConfigureKestrel(options =>
                options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1));
            var application = builder.Build();
            FakeCommerceIdentityService? service = null;
            try
            {
                service = new FakeCommerceIdentityService(application);
                service.Map();
                await application.StartAsync(cancellationToken).ConfigureAwait(false);
                service.BaseAddress = BoundLoopback.Read(application, Uri.UriSchemeHttp);
                return service;
            }
            catch (Exception failure)
            {
                try
                {
                    await CommerceFixtureCleanup.AfterFailureAsync(failure, application).ConfigureAwait(false);
                }
                finally
                {
                    service?._signingKey.Dispose();
                }

                throw;
            }
        }

        internal string MintAccessToken(
            string subject,
            IReadOnlyList<string> audiences,
            string authorizedParty,
            string resourceAccessAudience,
            IReadOnlyList<string> roles,
            Guid? organizationId = null)
        {
            var now = DateTimeOffset.UtcNow;
            var payload = new JsonObject
            {
                ["iss"] = IssuerText,
                ["sub"] = subject,
                ["aud"] = JsonArrayOf(audiences),
                ["azp"] = authorizedParty,
                ["typ"] = "Bearer",
                ["iat"] = now.ToUnixTimeSeconds(),
                ["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
                ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
                ["resource_access"] = new JsonObject
                {
                    [resourceAccessAudience] = new JsonObject
                    {
                        ["roles"] = JsonArrayOf(roles),
                    },
                },
            };
            if (organizationId is { } tenantId)
            {
                payload["organization"] = new JsonObject
                {
                    ["commerce-tenant-one"] = new JsonObject { ["id"] = tenantId.ToString("D") },
                };
            }

            return Sign(payload.ToJsonString());
        }

        private void Map()
        {
            _ = _application.MapGet(
                "/realms/" + RealmName + "/.well-known/openid-configuration",
                () => Results.Json(Metadata()));
            _ = _application.MapGet(
                "/realms/" + RealmName + "/protocol/openid-connect/certs",
                () => Results.Json(JsonWebKeySet()));
            _ = _application.MapPost(
                "/realms/" + RealmName + "/protocol/openid-connect/token",
                (Delegate)ExchangeAsync);
        }

        private static JsonArray JsonArrayOf(IEnumerable<string> values)
        {
            var array = new JsonArray();
            foreach (var value in values)
            {
                array.Add(JsonValue.Create(value));
            }

            return array;
        }

        private JsonObject Metadata() => new()
        {
            ["issuer"] = IssuerText,
            ["jwks_uri"] = new Uri(BaseAddress, "realms/" + RealmName + "/protocol/openid-connect/certs").AbsoluteUri,
            ["token_endpoint"] = TokenEndpoint.AbsoluteUri,
            ["authorization_endpoint"] = new Uri(BaseAddress, "realms/" + RealmName + "/protocol/openid-connect/auth").AbsoluteUri,
            ["response_types_supported"] = new JsonArray("code"),
            ["subject_types_supported"] = new JsonArray("public"),
            ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
            ["grant_types_supported"] = new JsonArray("client_credentials", "urn:ietf:params:oauth:grant-type:token-exchange"),
            ["token_endpoint_auth_methods_supported"] = new JsonArray("client_secret_post"),
        };

        private JsonObject JsonWebKeySet()
        {
            var parameters = _signingKey.ExportParameters(includePrivateParameters: false);
            return new JsonObject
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
            };
        }

        private async Task<IResult> ExchangeAsync(HttpContext context)
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            var subjectToken = form["subject_token"].ToString();
            var clientId = form["client_id"].ToString();
            var token = MintDelegatedToken(subjectToken, clientId);
            _exchanges.Enqueue(new RecordedExchange(
                form["grant_type"].ToString(),
                clientId,
                form["audience"].ToString(),
                form["scope"].ToString(),
                token));
            return Results.Json(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["access_token"] = token,
                ["expires_in"] = 300,
                ["token_type"] = "Bearer",
            });
        }

        private string MintDelegatedToken(string subjectToken, string clientId)
        {
            var subject = ReadSubject(subjectToken);
            var organization = ReadOrganization(subjectToken);
            var now = DateTimeOffset.UtcNow;
            var payload = new JsonObject
            {
                ["iss"] = IssuerText,
                ["sub"] = subject,
                ["aud"] = new JsonArray(CommerceAuth.OrdersHttpAudience),
                ["azp"] = clientId,
                ["typ"] = "Bearer",
                ["iat"] = now.ToUnixTimeSeconds(),
                ["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
                ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(),
                ["resource_access"] = new JsonObject
                {
                    [CommerceAuth.OrdersHttpAudience] = new JsonObject
                    {
                        ["roles"] = new JsonArray(
                            CommerceAuth.CustomerPermission,
                            CommerceAuth.OrdersReadPermission,
                            CommerceAuth.OrdersDecidePermission,
                            CommerceAuth.PlacementRecordPermission),
                    },
                },
            };
            if (organization is not null)
            {
                payload["organization"] = organization.DeepClone();
            }

            return Sign(payload.ToJsonString());
        }

        private string Sign(string payloadJson)
        {
            var header = new JsonObject
            {
                ["alg"] = "RS256",
                ["typ"] = "JWT",
                ["kid"] = KeyId,
            };
            var signingInput = Base64UrlEncoder.Encode(header.ToJsonString()) + "." + Base64UrlEncoder.Encode(payloadJson);
            var signature = _signingKey.SignData(
                Encoding.ASCII.GetBytes(signingInput),
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            return signingInput + "." + Base64UrlEncoder.Encode(signature);
        }

        private static string ReadSubject(string token)
        {
            using var payload = ReadPayload(token);
            return payload.RootElement.TryGetProperty("sub", out var subject) && subject.ValueKind == JsonValueKind.String
                ? subject.GetString() ?? throw new InvalidOperationException("The subject token has no subject.")
                : throw new InvalidOperationException("The subject token has no subject.");
        }

        private static JsonNode? ReadOrganization(string token)
        {
            using var payload = ReadPayload(token);
            return payload.RootElement.TryGetProperty("organization", out var organization)
                ? JsonNode.Parse(organization.GetRawText())
                : null;
        }

        private static JsonDocument ReadPayload(string token)
        {
            var parts = token.Split('.');
            return parts.Length != 3
                ? throw new InvalidOperationException("The subject token is malformed.")
                : JsonDocument.Parse(Base64UrlEncoder.Decode(parts[1]));
        }
    }

    /// <summary>Recording Orders HTTP backend that accepts every edge route and returns a declared success.</summary>
    private sealed class FakeOrdersUpstream : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly ConcurrentQueue<RecordedUpstreamRequest> _requests = new();

        private FakeOrdersUpstream(WebApplication application)
        {
            _application = application;
        }

        internal Uri Address { get; private set; } = null!;

        internal IReadOnlyList<RecordedUpstreamRequest> Requests => [.. _requests];

        /// <inheritdoc/>
        public async ValueTask DisposeAsync() =>
            await CommerceFixtureCleanup.StopAndDisposeAsync(_application, CancellationToken.None).ConfigureAwait(false);

        internal static async Task<FakeOrdersUpstream> StartAsync(CancellationToken cancellationToken)
        {
            var builder = WebApplication.CreateSlimBuilder();
            _ = builder.WebHost.ConfigureKestrel(options =>
                options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1));
            var application = builder.Build();
            try
            {
                var upstream = new FakeOrdersUpstream(application);
                application.Run(upstream.HandleAsync);
                await application.StartAsync(cancellationToken).ConfigureAwait(false);
                upstream.Address = BoundLoopback.Read(application, Uri.UriSchemeHttp);
                return upstream;
            }
            catch (Exception failure)
            {
                await CommerceFixtureCleanup.AfterFailureAsync(failure, application).ConfigureAwait(false);
                throw;
            }
        }

        private async Task HandleAsync(HttpContext context)
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            _requests.Enqueue(new RecordedUpstreamRequest(
                context.Request.Method,
                context.Request.Path.Value ?? string.Empty,
                context.Request.QueryString.Value ?? string.Empty,
                body,
                context.Request.Host.Value ?? string.Empty,
                context.Request.Headers.ToDictionary(
                    header => header.Key,
                    header => header.Value.ToString(),
                    StringComparer.OrdinalIgnoreCase)));
            context.Response.StatusCode = string.Equals(context.Request.Method, "POST", StringComparison.Ordinal)
                && string.Equals(context.Request.Path.Value, "/v1/commerce/orders", StringComparison.Ordinal)
                    ? StatusCodes.Status201Created
                    : StatusCodes.Status200OK;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{}", context.RequestAborted).ConfigureAwait(false);
        }
    }

    /// <summary>Runs the real private service authentication composition with recording handler substitutes.</summary>
    private sealed class PrivateServiceAuthHarness : IAsyncDisposable
    {
        private readonly WebApplication _application;

        private PrivateServiceAuthHarness(WebApplication application, Uri address, RpcRecorder recorder)
        {
            _application = application;
            Address = address;
            Recorder = recorder;
        }

        internal Uri Address { get; }

        internal RpcRecorder Recorder { get; }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync() =>
            await CommerceFixtureCleanup.StopAndDisposeAsync(_application, CancellationToken.None).ConfigureAwait(false);

        internal static async Task<PrivateServiceAuthHarness> StartAsync(
            PrivateServiceAuthKind kind,
            FakeCommerceIdentityService identity,
            Guid tenantId,
            CancellationToken cancellationToken)
        {
            var builder = WebApplication.CreateSlimBuilder();
            _ = builder.WebHost.ConfigureKestrel(options =>
                options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
            var authentication = new CommerceAuthOptions
            {
                ServerUrl = identity.BaseAddress,
                Realm = "commerce-test",
                PublicIssuer = identity.Issuer,
                Transport = SharedKernel.Infrastructure.Auth.IdentityTransport.IsolatedDevelopment,
                CustomerServerUrl = identity.BaseAddress,
                CustomerRealm = "commerce-test",
                CustomerIssuer = identity.Issuer,
                AdminServerUrl = identity.BaseAddress,
                AdminRealm = "commerce-test",
                AdminIssuer = identity.Issuer,
                TokenEndpoint = identity.TokenEndpoint,
                ClientId = "private-service-test-client",
                ClientSecret = "private-service-test-secret",
                InternalClientIds = [CommerceAuth.OrdersWorkloadClientId, CommerceAuth.LicensingWorkloadClientId],
            };
            var recorder = new RpcRecorder();
            _ = builder.Services.AddSingleton<ITenantDirectory>(new ActiveTenantDirectory(tenantId));
            _ = builder.Services.AddSingleton(recorder);
            _ = kind == PrivateServiceAuthKind.Orders
                ? builder.Services.AddCommerceOrdersServiceAuthV2(authentication)
                : builder.Services.AddCommerceLicensingServiceAuthV2(authentication);
            var application = builder.Build();
            try
            {
                _ = application.UseRouting();
                _ = application.UseAuthentication();
                _ = application.UseAuthorization();
                _ = kind == PrivateServiceAuthKind.Orders
                    ? application.MapGrpcService<RecordingOrdersService>()
                    : application.MapGrpcService<RecordingLicensingService>();
                await application.StartAsync(cancellationToken).ConfigureAwait(false);
                return new PrivateServiceAuthHarness(application, BoundLoopback.Read(application, Uri.UriSchemeHttp), recorder);
            }
            catch (Exception failure)
            {
                await CommerceFixtureCleanup.AfterFailureAsync(failure, application).ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>Records handler invocations so rejected private calls prove before-handler rejection.</summary>
    private sealed class RpcRecorder
    {
        private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);

        internal void Record(string operation) =>
            _ = _counts.AddOrUpdate(operation, 1, static (_, count) => count + 1);

        internal int Count(string operation) => _counts.GetValueOrDefault(operation);
    }

    /// <summary>Orders private handler protected by the real entitlement policy.</summary>
    /// <param name="recorder">Invocation recorder.</param>
    private sealed class RecordingOrdersService(RpcRecorder recorder) : OrdersV2.Orders.OrdersBase
    {
        /// <inheritdoc/>
        [Authorize(Policy = CommerceAuth.EntitlementCheckPolicy)]
        public override Task<OrdersV2.CheckCurrentEntitlementResponse> CheckCurrentEntitlement(
            OrdersV2.CheckCurrentEntitlementRequest request,
            ServerCallContext context)
        {
            _ = request;
            _ = context;
            recorder.Record("CheckCurrentEntitlement");
            return Task.FromResult(new OrdersV2.CheckCurrentEntitlementResponse { Eligible = false });
        }
    }

    /// <summary>Licensing private handlers protected by the real read and verify policies.</summary>
    /// <param name="recorder">Invocation recorder.</param>
    private sealed class RecordingLicensingService(RpcRecorder recorder) : LicensingV2.Licensing.LicensingBase
    {
        /// <inheritdoc/>
        [Authorize(Policy = CommerceAuth.LicenseReadPolicy)]
        public override Task<LicensingV2.GetCurrentLicenseResponse> GetCurrentLicense(
            LicensingV2.GetCurrentLicenseRequest request,
            ServerCallContext context)
        {
            _ = request;
            _ = context;
            recorder.Record("GetCurrentLicense");
            return Task.FromResult(new LicensingV2.GetCurrentLicenseResponse());
        }

        /// <inheritdoc/>
        [Authorize(Policy = CommerceAuth.LicenseVerifyPolicy)]
        public override Task<LicensingV2.VerifyLicenseResponse> VerifyLicense(
            LicensingV2.VerifyLicenseRequest request,
            ServerCallContext context)
        {
            _ = request;
            _ = context;
            recorder.Record("VerifyLicense");
            return Task.FromResult(new LicensingV2.VerifyLicenseResponse());
        }
    }

    private sealed class MemoryConfigurationOverrides
    {
        internal IConfigurationRoot Configuration { get; private set; } = null!;

        internal void Configure(WebApplicationBuilder builder)
        {
            Configuration = builder.Configuration;
            _ = builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["urls"] = "https://" + CommerceEdgeTls.LoopbackHost + ":0",
                ["Kestrel:Endpoints:Commerce:Url"] = "https://127.0.0.1:0",
            });
        }
    }

    private sealed class AdminEdgeHarness : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly SocketsHttpHandler _handler;

        private AdminEdgeHarness(WebApplication application, Uri address)
        {
            _application = application;
            Address = address;
            _handler = CommerceEdgeTls.CreateHandler();
            Client = new HttpClient(_handler, disposeHandler: false) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
        }

        internal Uri Address { get; }

        internal HttpClient Client { get; }

        internal Uri EffectiveAddress => BoundAddress(_application);

        /// <inheritdoc/>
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

        internal static Task<AdminEdgeHarness> StartAsync(
            FakeCommerceIdentityService identity,
            FakeOrdersUpstream upstream,
            CancellationToken cancellationToken,
            Action<WebApplicationBuilder>? configure = null) =>
            StartAsync(
                [
                    "--environment=Testing",
                    "--urls=https://127.0.0.1:0",
                    "--Commerce:Transport=IsolatedDevelopment",
                    "--Commerce:Orders:HttpAddress=" + upstream.Address.AbsoluteUri,
                    "--Commerce:Identity:ServerUrl=" + identity.BaseAddress.AbsoluteUri,
                    "--Commerce:Identity:Realm=commerce-test",
                    "--Commerce:Identity:PublicIssuer=" + identity.Issuer.AbsoluteUri.TrimEnd('/'),
                    "--Commerce:Identity:Transport=IsolatedDevelopment",
                    "--Commerce:Identity:TokenEndpoint=" + identity.TokenEndpoint.AbsoluteUri,
                    "--Commerce:Identity:ClientId=" + CommerceAuth.AdminGatewayClientId,
                    "--Commerce:Identity:ClientSecret=admin-edge-test-secret",
                ],
                configure,
                cancellationToken);

        private static async Task<AdminEdgeHarness> StartAsync(
            string[] arguments,
            Action<WebApplicationBuilder>? configure,
            CancellationToken cancellationToken)
        {
            var application = AdminGatewayHostApi.Build(arguments, builder =>
            {
                CommerceEdgeTls.Configure(builder);
                configure?.Invoke(builder);
            });
            try
            {
                await application.StartAsync(cancellationToken).ConfigureAwait(false);
                return new AdminEdgeHarness(application, BoundAddress(application));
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
                ?? throw new InvalidOperationException("The admin edge exposes no bound address.");
            return new Uri(feature.Addresses.Single());
        }
    }

    private sealed class CustomerEdgeHarness : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly SocketsHttpHandler _handler;

        private CustomerEdgeHarness(WebApplication application, Uri address)
        {
            _application = application;
            Address = address;
            _handler = CommerceEdgeTls.CreateHandler();
            Client = new HttpClient(_handler, disposeHandler: false) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
        }

        internal Uri Address { get; }

        internal HttpClient Client { get; }

        /// <inheritdoc/>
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

        internal static Task<CustomerEdgeHarness> StartAsync(
            FakeCommerceIdentityService identity,
            FakeOrdersUpstream upstream,
            CancellationToken cancellationToken) =>
            StartAsync(
                [
                    "--environment=Testing",
                    "--urls=https://127.0.0.1:0",
                    "--Commerce:Transport=IsolatedDevelopment",
                    "--Commerce:Orders:HttpAddress=" + upstream.Address.AbsoluteUri,
                    "--Commerce:Identity:ServerUrl=" + identity.BaseAddress.AbsoluteUri,
                    "--Commerce:Identity:Realm=commerce-test",
                    "--Commerce:Identity:PublicIssuer=" + identity.Issuer.AbsoluteUri.TrimEnd('/'),
                    "--Commerce:Identity:Transport=IsolatedDevelopment",
                    "--Commerce:Identity:TokenEndpoint=" + identity.TokenEndpoint.AbsoluteUri,
                    "--Commerce:Identity:ClientId=" + CommerceAuth.CustomerGatewayClientId,
                    "--Commerce:Identity:ClientSecret=customer-edge-test-secret",
                ],
                static application => new CustomerEdgeHarness(application, BoundAddress(application)),
                cancellationToken);

        private static async Task<CustomerEdgeHarness> StartAsync(
            string[] arguments,
            Func<WebApplication, CustomerEdgeHarness> create,
            CancellationToken cancellationToken)
        {
            var application = CustomerGatewayHostApi.Build(arguments, CommerceEdgeTls.Configure);
            try
            {
                await application.StartAsync(cancellationToken).ConfigureAwait(false);
                return create(application);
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
    }

    /// <summary>Named host environment used to exercise startup validation without a running process.</summary>
    /// <param name="environmentName">The environment name to report.</param>
    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        /// <inheritdoc/>
        public string EnvironmentName { get; set; } = environmentName;

        /// <inheritdoc/>
        public string ApplicationName { get; set; } = "Commerce.IntegrationTests";

        /// <inheritdoc/>
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        /// <inheritdoc/>
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

#pragma warning restore SA1204, SA1202, VSTHRD111, MA0004
