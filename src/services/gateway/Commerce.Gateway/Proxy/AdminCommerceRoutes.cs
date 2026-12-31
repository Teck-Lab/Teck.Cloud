using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>The exact nine admin edge operations of the frozen v1 route table.</summary>
/// <remarks>
/// Every route forwards the same verb and exact path to the fixed <c lang="text">orders-v1</c> cluster and
/// requires the staff policy named by the OpenAPI <c lang="text">x-required-permission</c> extension. The route
/// identifier equals the OpenAPI <c lang="text">operationId</c>.
/// </remarks>
public static class AdminCommerceRoutes
{
    /// <summary>Gets the admin operations admitted by the admin edge, in contract order.</summary>
    public static CommerceEdgeRoute[] PublicRoutes { get; } =
    [
        Route("listAdminCommerceOrders", "GET", "/v1/admin/commerce/tenants/{tenantId}/orders", CommerceAuth.OrdersReadPolicy),
        Route("getAdminCommerceOrder", "GET", "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}", CommerceAuth.OrdersReadPolicy),
        Route("decideAdminCommerceOrder", "POST", "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision", CommerceAuth.OrdersDecidePolicy),
        Route("recordAdminPlacementEvidence", "POST", "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence", CommerceAuth.PlacementRecordPolicy),
        Route("getAdminCommerceCatalog", "GET", "/v1/admin/commerce/tenants/{tenantId}/catalog", CommerceAuth.OrdersReadPolicy),
        Route("searchAdminCommerceOrganizations", "GET", "/v1/admin/commerce/organizations", CommerceAuth.OrdersReadPolicy),
        Route("resolveAdminCommerceOrder", "GET", "/v1/admin/commerce/order-lookup/{orderId}", CommerceAuth.OrdersReadPolicy),
        Route("getAdminCommerceWorkspace", "GET", "/v1/admin/commerce/tenants/{tenantId}/workspace", CommerceAuth.OrdersReadPolicy),
        Route("listAdminCommerceOrderWorkQueue", "GET", "/v1/admin/commerce/order-work-queue", CommerceAuth.OrdersReadPolicy),
    ];

    /// <summary>Creates the YARP route identifiers of the admin operations.</summary>
    /// <returns>The nine route identifiers in contract order.</returns>
    public static IReadOnlyList<string> RouteIds() => [.. PublicRoutes.Select(route => route.RouteId)];

    private static CommerceEdgeRoute Route(
        string routeId,
        string method,
        string path,
        string authorizationPolicy) =>
        new()
        {
            RouteId = routeId,
            Method = method,
            Path = path,
            ClusterId = CommerceEdgeRouteTable.OrdersClusterId,
            AuthorizationPolicy = authorizationPolicy,
        };
}
