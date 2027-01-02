using System.Net;
using System.Text.Json;
using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Hosting;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Host.Http.GetAdminCommerceCatalog;
using Teck.Cloud.Commerce.Orders.Host.Http.GetCommerceCatalog;
using Wolverine;
using Xunit;
using Yarp.ReverseProxy.Configuration;
using AdminGatewayHostApi = Teck.Cloud.Commerce.AdminGateway.Host.AdminGatewayHost;
using CustomerGatewayHostApi = Teck.Cloud.Commerce.CustomerGateway.Host.CustomerGatewayHost;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Verifies the installed YARP boundaries independently of service operations.</summary>
public sealed class CommerceTopologyInventoryTests
{
    /// <summary>Each edge admits its own versioned namespace on the configured Orders destination.</summary>
    /// <returns>The inventory assertion task.</returns>
    [Fact]
    public async Task EdgesUseAudiencePrefixes()
    {
        var address = new Uri("http://127.0.0.1:14081");
        await using var customer = BuildEdge(CustomerGatewayHostApi.Build, "commerce-customer-gateway", address);
        await using var admin = BuildEdge(AdminGatewayHostApi.Build, "commerce-admin-gateway", address);
        AssertEdge(customer, address, "/v{version:int:min(1)}/commerce/{**remainder}", CommerceAuth.CustomerPolicy);
        AssertEdge(admin, address, "/v{version:int:min(1)}/admin/commerce/{**remainder}", "commerce.staff");
    }

    /// <summary>An RPC-only release has no audience documents.</summary>
    /// <returns>The live index assertion.</returns>
    [Fact]
    public async Task PrivateReleaseIsAbsentFromGatewayDiscovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        _ = builder.Services.AddAuthorization();
        builder.Services.AddServiceApi("licensing", "Licensing", [1]);
        await using var service = builder.Build();
        service.UseServiceApi();
        await service.StartAsync(ct).ConfigureAwait(true);
        using var client = new HttpClient { BaseAddress = new Uri(service.Urls.Single()) };
        var body = await client.GetStringAsync(new Uri("/openapi/index.json", UriKind.Relative), ct).ConfigureAwait(true);
        using var index = JsonDocument.Parse(body);
        index.RootElement.EnumerateArray().ShouldBeEmpty();
    }

    /// <summary>Real grouped endpoints are discovered separately by both gateway hosts.</summary>
    /// <param name="admin">Whether to run the staff gateway.</param>
    /// <returns>The live discovery check.</returns>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GatewayDiscoversAudienceReleases(bool admin)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        _ = builder.Services.AddAuthorization();
        _ = builder.Services.AddScoped<OperationContext>();
        _ = builder.Services.AddWolverine(options => options.Discovery.DisableConventionalDiscovery());
        List<Type> endpoints = [typeof(GetAdminCommerceCatalogEndpoint), typeof(GetCommerceCatalogEndpoint), typeof(AdminFutureEndpoint)];
        builder.Services.AddServiceApi("orders", "Orders", [1, 2], endpoints);
        await using var service = builder.Build();
        service.UseServiceApi();
        await service.StartAsync(ct).ConfigureAwait(true);
        var origin = new Uri(service.Urls.Single());
        await AssertReleaseIndexAsync(origin, ct).ConfigureAwait(true);

        var audience = admin ? "admin" : "customer";
        var opposite = admin ? "customer" : "admin";
        await using var edge = BuildEdge(
            admin ? AdminGatewayHostApi.Build : CustomerGatewayHostApi.Build, "commerce-" + audience + "-gateway", origin);
        await edge.StartAsync(ct).ConfigureAwait(true);
        using var handler = CommerceEdgeTls.CreateHandler();
        using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri(edge.Urls.Single()) };
        var html = await client.GetStringAsync(new Uri("/scalar/", UriKind.Relative), ct).ConfigureAwait(true);
        html.ShouldContain("orders-" + audience + "-v1");
        html.ShouldNotContain("orders-" + opposite);
        html.ShouldNotContain("orders-customer-v2");
        if (admin)
        {
            html.ShouldContain("orders-admin-v2");
        }

        var json = await client.GetStringAsync(new Uri("/openapi/orders-" + audience + "-v1.json", UriKind.Relative), ct).ConfigureAwait(true);
        using var document = JsonDocument.Parse(json);
        var path = document.RootElement.GetProperty("paths").EnumerateObject().ShouldHaveSingleItem();
        path.Name.ShouldBe(admin ? "/v1/admin/commerce/tenants/{tenantId}/catalog" : "/v1/commerce/catalog");
        using var denied = await client.GetAsync(new Uri("/openapi/orders-" + opposite + "-v1.json", UriKind.Relative), ct).ConfigureAwait(true);
        denied.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var deniedCustomerV2 = await client.GetAsync(new Uri("/openapi/orders-customer-v2.json", UriKind.Relative), ct).ConfigureAwait(true);
        deniedCustomerV2.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        if (admin)
        {
            var v2Json = await client.GetStringAsync(new Uri("/openapi/orders-admin-v2.json", UriKind.Relative), ct).ConfigureAwait(true);
            using var v2 = JsonDocument.Parse(v2Json);
            v2.RootElement.GetProperty("paths").TryGetProperty("/v2/admin/commerce/future", out var future).ShouldBeTrue();
            future.GetProperty("get").GetProperty("operationId").GetString().ShouldBe("adminFuture");
        }
        else
        {
            using var deniedAdminV2 = await client.GetAsync(new Uri("/openapi/orders-admin-v2.json", UriKind.Relative), ct).ConfigureAwait(true);
            deniedAdminV2.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }
    }

    private static async Task AssertReleaseIndexAsync(Uri origin, CancellationToken cancellationToken)
    {
        using var direct = new HttpClient { BaseAddress = origin };
        var indexBody = await direct.GetStringAsync(
            new Uri("/openapi/index.json", UriKind.Relative), cancellationToken).ConfigureAwait(true);
        using var index = JsonDocument.Parse(indexBody);
        var names = index.RootElement.EnumerateArray()
            .Select(static entry => entry.GetProperty("name").GetString() ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);
        names.SetEquals(["orders-admin-v1", "orders-customer-v1", "orders-admin-v2"]).ShouldBeTrue();
    }

    private static void AssertEdge(WebApplication application, Uri destination, string pattern, string policy)
    {
        var proxy = application.Services.GetRequiredService<IProxyConfigProvider>().GetConfig();
        var route = proxy.Routes.ShouldHaveSingleItem();
        route.Match.Path.ShouldBe(pattern);
        route.Match.Methods.ShouldBeNull();
        route.AuthorizationPolicy.ShouldBe(policy);
        var cluster = proxy.Clusters.ShouldHaveSingleItem();
        cluster.ClusterId.ShouldBe("orders");
        route.ClusterId.ShouldBe(cluster.ClusterId);
        cluster.Destinations.ShouldNotBeNull().Values.ShouldHaveSingleItem().Address.ShouldBe(destination.AbsoluteUri);
    }

    private static WebApplication BuildEdge(Func<string[], Action<WebApplicationBuilder>, WebApplication> build, string clientId, Uri destination) =>
        build(
        [
            "--environment=Testing",
            "--urls=https://127.0.0.1:0",
            "--Commerce:Transport=IsolatedDevelopment",
            "--Commerce:ApiCatalog:Enabled=true",
            "--Commerce:ApiCatalog:Trust:Fingerprint=fixture",
            "--Commerce:Orders:HttpAddress=" + destination,
            "--Commerce:Identity:ServerUrl=http://127.0.0.1:1",
            "--Commerce:Identity:Realm=teck-local",
            "--Commerce:Identity:PublicIssuer=http://127.0.0.1:1/realms/teck-local",
            "--Commerce:Identity:Transport=IsolatedDevelopment",
            "--Commerce:Identity:TokenEndpoint=http://127.0.0.1:1/realms/teck-local/protocol/openid-connect/token",
            "--Commerce:Identity:ClientId=" + clientId,
            "--Commerce:Identity:ClientSecret=fixture-edge-client-secret",
        ],
        CommerceEdgeTls.Configure);

    internal sealed class AdminFutureGroup : Group
    {
        public AdminFutureGroup()
        {
            Configure("{version}" + CommercePaths.Admin, static endpoint => endpoint.Tags(ApiAudience.Admin));
        }
    }

    internal sealed class AdminFutureEndpoint : EndpointWithoutRequest
    {
        /// <inheritdoc/>
        public override void Configure()
        {
            _ = Version(2);
            Get("/future");
            Group<AdminFutureGroup>();
            Options(route => route.WithName("adminFuture"));
        }

        /// <inheritdoc/>
        public override Task HandleAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
