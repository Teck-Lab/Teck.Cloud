using System.Collections.ObjectModel;
using Microsoft.AspNetCore.Http;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>The exact four admin edge operations of the frozen v1 route table.</summary>
/// <remarks>
/// Every route forwards the same verb and exact path to the fixed <c lang="text">orders-v1</c> cluster and
/// requires the staff policy named by the OpenAPI <c lang="text">x-required-permission</c> extension. The route
/// identifier equals the OpenAPI <c lang="text">operationId</c>.
/// </remarks>
public static class AdminCommerceRoutes
{
    private static readonly IReadOnlyList<CommerceProblemRule> ReadProblems = Rules(
        Rule(StatusCodes.Status400BadRequest, CommerceErrorCodes.InvalidRequest),
        Rule(StatusCodes.Status401Unauthorized, CommerceErrorCodes.Unauthenticated),
        Rule(StatusCodes.Status403Forbidden, CommerceErrorCodes.Forbidden),
        Rule(StatusCodes.Status404NotFound, CommerceErrorCodes.NotFound),
        Rule(StatusCodes.Status503ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable));

    private static readonly IReadOnlyList<CommerceProblemRule> WriteProblems = Rules(
        Rule(StatusCodes.Status400BadRequest, CommerceErrorCodes.InvalidRequest),
        Rule(StatusCodes.Status401Unauthorized, CommerceErrorCodes.Unauthenticated),
        Rule(StatusCodes.Status403Forbidden, CommerceErrorCodes.Forbidden),
        Rule(StatusCodes.Status404NotFound, CommerceErrorCodes.NotFound),
        Rule(StatusCodes.Status409Conflict, CommerceErrorCodes.StaleRevision),
        Rule(StatusCodes.Status409Conflict, CommerceErrorCodes.InvalidTransition),
        Rule(StatusCodes.Status503ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable));

    /// <summary>Gets the admin operations admitted by the admin edge, in contract order.</summary>
    public static CommerceEdgeRoute[] PublicRoutes { get; } =
    [
        Route("listAdminCommerceOrders", "GET", "/v1/admin/commerce/tenants/{tenantId}/orders", CommerceAuth.OrdersReadPolicy, StatusCodes.Status200OK, ReadProblems),
        Route("getAdminCommerceOrder", "GET", "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}", CommerceAuth.OrdersReadPolicy, StatusCodes.Status200OK, ReadProblems),
        Route("decideAdminCommerceOrder", "POST", "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/decision", CommerceAuth.OrdersDecidePolicy, StatusCodes.Status200OK, WriteProblems),
        Route("recordAdminPlacementEvidence", "POST", "/v1/admin/commerce/tenants/{tenantId}/orders/{orderId}/placement-evidence", CommerceAuth.PlacementRecordPolicy, StatusCodes.Status200OK, WriteProblems),
    ];

    /// <summary>Creates the YARP route identifiers of the admin operations.</summary>
    /// <returns>The four route identifiers in contract order.</returns>
    public static IReadOnlyList<string> RouteIds() => [.. PublicRoutes.Select(route => route.RouteId)];

    private static CommerceEdgeRoute Route(
        string routeId,
        string method,
        string path,
        string authorizationPolicy,
        int successStatus,
        IReadOnlyList<CommerceProblemRule> allowedProblems) =>
        new()
        {
            RouteId = routeId,
            Method = method,
            Path = path,
            ClusterId = CommerceEdgeRouteTable.OrdersClusterId,
            AuthorizationPolicy = authorizationPolicy,
            SuccessStatus = successStatus,
            AllowedProblems = allowedProblems,
        };

    private static ReadOnlyCollection<CommerceProblemRule> Rules(params CommerceProblemRule[] rules) => Array.AsReadOnly(rules);

    private static CommerceProblemRule Rule(int status, string code) => new() { Status = status, Code = code };
}
