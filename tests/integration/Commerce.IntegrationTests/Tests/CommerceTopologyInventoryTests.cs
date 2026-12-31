using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Teck.Cloud.Commerce.Contracts;
using Xunit;
using Yarp.ReverseProxy.Configuration;
using AdminGatewayHostApi = Teck.Cloud.Commerce.AdminGateway.Host.AdminGatewayHost;
using CustomerGatewayHostApi = Teck.Cloud.Commerce.CustomerGateway.Host.CustomerGatewayHost;

namespace Commerce.IntegrationTests.Tests;

/// <summary>
/// Asserts the assembled YARP route inventory of both public edges against the authoritative
/// <c lang="text">edge-topology.json</c> route table and the frozen OpenAPI authorization permissions.
/// </summary>
public sealed class CommerceTopologyInventoryTests
{
    private const string ContractDirectory = "Contracts";
    private const string TopologyFile = "edge-topology.json";
    private const string OrdersCluster = "orders-v1";

    private static readonly Dictionary<string, string> ExpectedPolicies = new(StringComparer.Ordinal)
    {
        ["getCommerceCatalog"] = CommerceAuth.CustomerPolicy,
        ["getCommerceBasket"] = CommerceAuth.CustomerPolicy,
        ["putCommerceBasket"] = CommerceAuth.CustomerPolicy,
        ["listCommerceOrders"] = CommerceAuth.CustomerPolicy,
        ["createCommerceOrder"] = CommerceAuth.CustomerPolicy,
        ["getCommerceOrder"] = CommerceAuth.CustomerPolicy,
        ["listAdminCommerceOrders"] = CommerceAuth.OrdersReadPolicy,
        ["getAdminCommerceOrder"] = CommerceAuth.OrdersReadPolicy,
        ["decideAdminCommerceOrder"] = CommerceAuth.OrdersDecidePolicy,
        ["recordAdminPlacementEvidence"] = CommerceAuth.PlacementRecordPolicy,
        ["getAdminCommerceCatalog"] = CommerceAuth.OrdersReadPolicy,
        ["searchAdminCommerceOrganizations"] = CommerceAuth.OrdersReadPolicy,
        ["resolveAdminCommerceOrder"] = CommerceAuth.OrdersReadPolicy,
        ["getAdminCommerceWorkspace"] = CommerceAuth.OrdersReadPolicy,
        ["listAdminCommerceOrderWorkQueue"] = CommerceAuth.OrdersReadPolicy,
    };

    /// <summary>Each edge exposes exactly its documented routes with the exact id, verb, path, cluster and policy.</summary>
    /// <returns>The inventory assertion task.</returns>
    [Fact]
    public async Task AssembledEdgesExposeExactlyTheDocumentedRoutes()
    {
        var topology = ReadTopology();
        var policies = ReadOpenApiPolicies();
        var customerHttp = new Uri("http://127.0.0.1:14081");
        var adminHttp = new Uri("http://127.0.0.1:14082");

        var customer = BuildEdge(CustomerGatewayHostApi.Build, "commerce-customer-gateway", customerHttp);
        var admin = BuildEdge(AdminGatewayHostApi.Build, "commerce-admin-gateway", adminHttp);

        try
        {
            var customerRoutes = Routes(customer);
            var adminRoutes = Routes(admin);

            customerRoutes.Length.ShouldBe(6, "the customer edge owns exactly the six customer operations");
            adminRoutes.Length.ShouldBe(9, "the admin edge owns exactly the nine admin operations");
            (customerRoutes.Length + adminRoutes.Length).ShouldBe(15);

            AssertEdge(customerRoutes, topology, policies, "customer", customer, customerHttp);
            AssertEdge(adminRoutes, topology, policies, "admin", admin, adminHttp);
            customerRoutes.Select(route => route.RouteId).Intersect(adminRoutes.Select(route => route.RouteId), StringComparer.Ordinal).ShouldBeEmpty();

            AssertTopologyConsistency(topology, policies);
        }
        finally
        {
            await customer.DisposeAsync().ConfigureAwait(true);
            await admin.DisposeAsync().ConfigureAwait(true);
        }
    }

    private static void AssertEdge(
        RouteConfig[] routes,
        IReadOnlyList<TopologyRoute> topology,
        Dictionary<string, string> policies,
        string edge,
        WebApplication application,
        Uri destination)
    {
        var expected = topology
            .Where(route => string.Equals(route.Edge, edge, StringComparison.Ordinal))
            .Order(Comparer<TopologyRoute>.Create(static (left, right) => string.CompareOrdinal(left.RouteId, right.RouteId)))
            .ToArray();
        expected.Length.ShouldBeGreaterThan(0);
        routes.Length.ShouldBe(expected.Length);
        routes.Select(route => route.RouteId).Order(StringComparer.Ordinal).ShouldBe(expected.Select(route => route.RouteId).Order(StringComparer.Ordinal));

        var cluster = application.Services.GetRequiredService<IProxyConfigProvider>().GetConfig().Clusters
            .Single(item => string.Equals(item.ClusterId, OrdersCluster, StringComparison.Ordinal));
        var destinations = cluster.Destinations.ShouldNotBeNull();
        destinations.Values.Single().Address.ShouldBe(destination.AbsoluteUri);

        foreach (var route in routes)
        {
            var contract = expected.Single(item => string.Equals(item.RouteId, route.RouteId, StringComparison.Ordinal));
            route.ClusterId.ShouldBe(OrdersCluster, route.RouteId + " must use the Orders HTTP cluster");
            var match = route.Match.ShouldNotBeNull();
            var methods = match.Methods.ShouldNotBeNull();
            methods.Count.ShouldBe(1, route.RouteId + " is a single-verb route");
            methods[0].ShouldBe(contract.Method);
            route.Match.Path.ShouldBe(contract.Path);
            route.AuthorizationPolicy.ShouldBe(contract.Policy);
            policies[route.RouteId].ShouldBe(contract.Policy, route.RouteId + " policy must equal its OpenAPI x-required-permission");
        }
    }

    private static void AssertTopologyConsistency(IReadOnlyList<TopologyRoute> topology, Dictionary<string, string> policies)
    {
        string[] allowedMethods = ["GET", "PUT", "POST", "DELETE", "PATCH"];
        topology.Count.ShouldBe(15);
        topology.Select(route => route.RouteId).Distinct(StringComparer.Ordinal).Count().ShouldBe(15);
        topology.Count(route => string.Equals(route.Edge, "customer", StringComparison.Ordinal)).ShouldBe(6);
        topology.Count(route => string.Equals(route.Edge, "admin", StringComparison.Ordinal)).ShouldBe(9);
        foreach (var route in topology)
        {
            allowedMethods.Contains(route.Method, StringComparer.Ordinal).ShouldBeTrue();
            route.Method.ShouldBe(route.Method.ToUpperInvariant());
            route.ClusterId.ShouldBe(OrdersCluster);
            route.Path.ShouldStartWith("/v1/");
            route.Policy.ShouldBe(policies[route.RouteId]);
            route.Policy.ShouldBe(ExpectedPolicies[route.RouteId]);
        }

        topology.Select(route => route.RouteId).Order(StringComparer.Ordinal).ShouldBe(policies.Keys.Order(StringComparer.Ordinal));
        ExpectedPolicies.Count.ShouldBe(15);
        ExpectedPolicies.Keys.Order(StringComparer.Ordinal).ShouldBe(policies.Keys.Order(StringComparer.Ordinal));
    }

    private static RouteConfig[] Routes(WebApplication application) =>
        [.. application.Services.GetRequiredService<IProxyConfigProvider>().GetConfig().Routes];

    private static WebApplication BuildEdge(Func<string[], WebApplication> build, string clientId, Uri destination) =>
        build(
        [
            "--environment=Testing",
            "--urls=https://127.0.0.1:0",
            "--Commerce:Transport=IsolatedDevelopment",
            "--Commerce:Orders:HttpAddress=" + destination,
            "--Commerce:Identity:ServerUrl=http://127.0.0.1:1",
            "--Commerce:Identity:Realm=teck-local",
            "--Commerce:Identity:PublicIssuer=http://127.0.0.1:1/realms/teck-local",
            "--Commerce:Identity:Transport=IsolatedDevelopment",
            "--Commerce:Identity:TokenEndpoint=http://127.0.0.1:1/realms/teck-local/protocol/openid-connect/token",
            "--Commerce:Identity:ClientId=" + clientId,
            "--Commerce:Identity:ClientSecret=fixture-edge-client-secret",
        ]);

    private static IReadOnlyList<TopologyRoute> ReadTopology()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, ContractDirectory, TopologyFile)));
        var root = document.RootElement;
        root.GetProperty("schemaVersion").GetInt32().ShouldBe(1);
        var policies = ReadOpenApiPolicies();
        return
        [
            .. root.GetProperty("routes").EnumerateArray().Select(route =>
            {
                var operationId = route.GetProperty("operationId").GetString()!;
                policies.ContainsKey(operationId).ShouldBeTrue(operationId + " must exist in the frozen OpenAPI documents");
                return new TopologyRoute(
                    route.GetProperty("edge").GetString()!,
                    operationId,
                    route.GetProperty("method").GetString()!,
                    route.GetProperty("path").GetString()!,
                    route.GetProperty("clusterId").GetString()!,
                    ExpectedPolicies[operationId]);
            }),
        ];
    }

    /// <summary>Reads each OpenAPI operation's <c lang="text">x-required-permission</c> in document order.</summary>
    /// <returns>The operation identifier to required permission map.</returns>
    private static Dictionary<string, string> ReadOpenApiPolicies()
    {
        var policies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in new[] { "customer.openapi.yaml", "admin.openapi.yaml" })
        {
            var path = Path.Combine(AppContext.BaseDirectory, ContractDirectory, file);
            var operationId = string.Empty;
            foreach (var line in File.ReadLines(path))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("operationId:", StringComparison.Ordinal))
                {
                    operationId = trimmed["operationId:".Length..].Trim();
                    continue;
                }

                if (trimmed.StartsWith("x-required-permission:", StringComparison.Ordinal))
                {
                    operationId.ShouldNotBeNullOrWhiteSpace(file + " has a permission before its operationId");
                    policies.Add(operationId, trimmed["x-required-permission:".Length..].Trim());
                }
            }
        }

        return policies;
    }

    private sealed record TopologyRoute(string Edge, string RouteId, string Method, string Path, string ClusterId, string Policy);
}
