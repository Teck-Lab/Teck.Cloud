using System.Collections.ObjectModel;
using Microsoft.AspNetCore.Http;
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
    private static readonly IReadOnlyList<CommerceProblemRule> ReadProblems = Rules(
        Rule(StatusCodes.Status401Unauthorized, CommerceErrorCodes.Unauthenticated),
        Rule(StatusCodes.Status403Forbidden, CommerceErrorCodes.Forbidden),
        Rule(StatusCodes.Status503ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable));

    private static readonly IReadOnlyList<CommerceProblemRule> PagedReadProblems = Rules(
        Rule(StatusCodes.Status400BadRequest, CommerceErrorCodes.InvalidRequest),
        Rule(StatusCodes.Status401Unauthorized, CommerceErrorCodes.Unauthenticated),
        Rule(StatusCodes.Status403Forbidden, CommerceErrorCodes.Forbidden),
        Rule(StatusCodes.Status404NotFound, CommerceErrorCodes.NotFound),
        Rule(StatusCodes.Status503ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable));

    private static readonly IReadOnlyList<CommerceProblemRule> BasketProblems = Rules(
        Rule(StatusCodes.Status400BadRequest, CommerceErrorCodes.InvalidRequest),
        Rule(StatusCodes.Status401Unauthorized, CommerceErrorCodes.Unauthenticated),
        Rule(StatusCodes.Status403Forbidden, CommerceErrorCodes.Forbidden),
        Rule(StatusCodes.Status409Conflict, CommerceErrorCodes.StaleRevision),
        Rule(StatusCodes.Status422UnprocessableEntity, CommerceErrorCodes.UnsupportedOption),
        Rule(StatusCodes.Status503ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable));

    private static readonly IReadOnlyList<CommerceProblemRule> CreateProblems = Rules(
        Rule(StatusCodes.Status400BadRequest, CommerceErrorCodes.InvalidRequest),
        Rule(StatusCodes.Status401Unauthorized, CommerceErrorCodes.Unauthenticated),
        Rule(StatusCodes.Status403Forbidden, CommerceErrorCodes.Forbidden),
        Rule(StatusCodes.Status404NotFound, CommerceErrorCodes.NotFound),
        Rule(StatusCodes.Status409Conflict, CommerceErrorCodes.IdempotencyConflict),
        Rule(StatusCodes.Status409Conflict, CommerceErrorCodes.StaleRevision),
        Rule(StatusCodes.Status409Conflict, CommerceErrorCodes.InvalidTransition),
        Rule(StatusCodes.Status503ServiceUnavailable, CommerceErrorCodes.DependencyUnavailable));

    /// <summary>Gets the customer operations admitted by the customer edge, in contract order.</summary>
    public static CommerceEdgeRoute[] PublicRoutes { get; } =
    [
        Route("getCommerceCatalog", "GET", "/v1/commerce/catalog", StatusCodes.Status200OK, ReadProblems),
        Route("getCommerceBasket", "GET", "/v1/commerce/basket", StatusCodes.Status200OK, ReadProblems),
        Route("putCommerceBasket", "PUT", "/v1/commerce/basket", StatusCodes.Status200OK, BasketProblems),
        Route("listCommerceOrders", "GET", "/v1/commerce/orders", StatusCodes.Status200OK, PagedReadProblems),
        Route("createCommerceOrder", "POST", "/v1/commerce/orders", StatusCodes.Status201Created, CreateProblems, requiresIdempotencyKey: true),
        Route("getCommerceOrder", "GET", "/v1/commerce/orders/{orderId}", StatusCodes.Status200OK, PagedReadProblems),
    ];

    /// <summary>Creates the YARP route identifiers of the customer operations.</summary>
    /// <returns>The six route identifiers in contract order.</returns>
    public static IReadOnlyList<string> RouteIds() => [.. PublicRoutes.Select(route => route.RouteId)];

    private static CommerceEdgeRoute Route(
        string routeId,
        string method,
        string path,
        int successStatus,
        IReadOnlyList<CommerceProblemRule> allowedProblems,
        bool requiresIdempotencyKey = false) =>
        new()
        {
            RouteId = routeId,
            Method = method,
            Path = path,
            ClusterId = CommerceEdgeRouteTable.OrdersClusterId,
            AuthorizationPolicy = CommerceAuth.CustomerPolicy,
            SuccessStatus = successStatus,
            AllowedProblems = allowedProblems,
            RequiresIdempotencyKey = requiresIdempotencyKey,
        };

    private static ReadOnlyCollection<CommerceProblemRule> Rules(params CommerceProblemRule[] rules) => Array.AsReadOnly(rules);

    private static CommerceProblemRule Rule(int status, string code) => new() { Status = status, Code = code };
}
