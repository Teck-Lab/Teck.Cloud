using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Orders.IntegrationTests;

/// <summary>Asserts the running private hosts expose only the three retained v2 RPCs and no reflection surface.</summary>
/// <param name="keycloak">The shared disposable identity provider that owns the real commerce stack.</param>
[Collection(OrdersSuite.Name)]
public sealed class CommercePrivateRpcInventoryTests(CommerceKeycloakFixture keycloak)
{
    private static readonly string[] OrdersRpc =
    [
        "/teck.cloud.commerce.orders.v2.Orders/CheckCurrentEntitlement",
    ];

    /// <summary>The assembled Orders host maps exactly one v2 RPC and no v1 service or reflection endpoint.</summary>
    /// <returns>The inventory assertion task.</returns>
    [Fact]
    public async Task OrdersHostExposesOnlyTheV2EntitlementRpc()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var stack = await OrdersHarness.StartAsync(keycloak, cancellationToken).ConfigureAwait(true);

        var routes = GrpcRoutes(stack.Orders.Application);
        routes.ShouldBe(OrdersRpc);
        routes.ShouldAllBe(route => route.Contains(".v2.", StringComparison.Ordinal));
        routes.ShouldAllBe(route => !route.Contains(".v1.", StringComparison.Ordinal));
        routes.ShouldAllBe(route => !route.Contains("reflection", StringComparison.OrdinalIgnoreCase));
    }

    private static string[] GrpcRoutes(Microsoft.AspNetCore.Builder.WebApplication application)
    {
        var patterns = application.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .Where(pattern => pattern?.StartsWith('/') == true
                && !pattern.Contains('{', StringComparison.Ordinal)
                && (pattern.Contains(".v1.", StringComparison.Ordinal)
                    || pattern.Contains(".v2.", StringComparison.Ordinal)
                    || pattern.Contains("reflection", StringComparison.OrdinalIgnoreCase)))
            .Order(StringComparer.Ordinal)
            .ToArray();
        return [.. patterns.Select(pattern => pattern ?? string.Empty)];
    }
}
