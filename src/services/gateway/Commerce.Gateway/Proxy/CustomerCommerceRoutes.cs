using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>The exact six customer edge operations of the frozen v1 route table.</summary>
/// <remarks>
/// Every route forwards the same verb and exact path to the fixed <c lang="text">orders-v1</c> cluster and
/// requires the customer policy. The table mirrors <c lang="text">docs/contracts/commerce/v1/edge-topology.json</c>;
/// the route identifier equals the OpenAPI <c lang="text">operationId</c>.
/// </remarks>
public static class CustomerCommerceRoutes
{
    /// <summary>Gets the customer operations admitted by the customer edge, in contract order.</summary>
    public static CommerceEdgeRoute[] PublicRoutes { get; } =
    [
        Route("getCommerceCatalog", "GET", "/v1/commerce/catalog"),
        Route("getCommerceBasket", "GET", "/v1/commerce/basket"),
        Route("putCommerceBasket", "PUT", "/v1/commerce/basket"),
        Route("listCommerceOrders", "GET", "/v1/commerce/orders"),
        Route("createCommerceOrder", "POST", "/v1/commerce/orders", requiresIdempotencyKey: true),
        Route("getCommerceOrder", "GET", "/v1/commerce/orders/{orderId}"),
    ];

    /// <summary>Creates the YARP route identifiers of the customer operations.</summary>
    /// <returns>The six route identifiers in contract order.</returns>
    public static IReadOnlyList<string> RouteIds() => [.. PublicRoutes.Select(route => route.RouteId)];

    private static CommerceEdgeRoute Route(
        string routeId,
        string method,
        string path,
        bool requiresIdempotencyKey = false) =>
        new()
        {
            RouteId = routeId,
            Method = method,
            Path = path,
            ClusterId = CommerceEdgeRouteTable.OrdersClusterId,
            AuthorizationPolicy = CommerceAuth.CustomerPolicy,
            RequiresIdempotencyKey = requiresIdempotencyKey,
        };
}
