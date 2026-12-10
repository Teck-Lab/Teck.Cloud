using System.Collections.Frozen;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>The frozen route identity shared by both public commerce edges.</summary>
internal static class CommerceEdgeRouteTable
{
    /// <summary>The only business cluster; Orders owns every public operation.</summary>
    internal const string OrdersClusterId = "orders-v1";

    private static readonly FrozenDictionary<string, CommerceEdgeRoute> Routes = CustomerCommerceRoutes.PublicRoutes
        .Concat(AdminCommerceRoutes.PublicRoutes)
        .ToFrozenDictionary(route => route.RouteId, StringComparer.Ordinal);

    /// <summary>Finds one admitted operation by its exact YARP route identifier.</summary>
    /// <param name="routeId">The configured route identifier.</param>
    /// <returns>The matching operation, or null when the identifier is not part of the frozen table.</returns>
    internal static CommerceEdgeRoute? Find(string? routeId) =>
        routeId is not null && Routes.TryGetValue(routeId, out var route) ? route : null;
}
