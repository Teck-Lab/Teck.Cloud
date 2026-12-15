using Microsoft.AspNetCore.Http;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>One public commerce edge operation admitted by exactly one route.</summary>
public sealed class CommerceEdgeRoute
{
    /// <summary>Gets the YARP route identifier; it equals the OpenAPI <c lang="text">operationId</c> exactly.</summary>
    public required string RouteId { get; init; }

    /// <summary>Gets the exact uppercase HTTP method admitted by the route.</summary>
    public required string Method { get; init; }

    /// <summary>Gets the exact public path template admitted by the route.</summary>
    public required string Path { get; init; }

    /// <summary>Gets the fixed Orders contract cluster; never selected by a request.</summary>
    public required string ClusterId { get; init; }

    /// <summary>Gets the named authorization policy required before the request is proxied.</summary>
    public required string AuthorizationPolicy { get; init; }

    /// <summary>Gets the single declared success status of the operation.</summary>
    public required int SuccessStatus { get; init; }

    /// <summary>Gets the Problem status and code pairs the operation declares in the frozen contract.</summary>
    public required IReadOnlyList<CommerceProblemRule> AllowedProblems { get; init; }

    /// <summary>Gets a value indicating whether the operation requires a canonical UUID <c lang="text">Idempotency-Key</c>.</summary>
    public bool RequiresIdempotencyKey { get; init; }

    /// <summary>Checks the exact method and case-sensitive path of the admitted operation.</summary>
    /// <param name="context">The incoming request.</param>
    /// <returns>True only when the request targets this operation exactly.</returns>
    public bool MatchesRequest(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return string.Equals(context.Request.Method, Method, StringComparison.Ordinal)
            && MatchesPath(context.Request.Path);
    }

    /// <summary>Checks whether the operation declares one Problem status and code pair.</summary>
    /// <param name="status">The actual upstream HTTP status.</param>
    /// <param name="code">The frozen problem code.</param>
    /// <returns>True only when the pair is declared for this operation.</returns>
    public bool Allows(int status, string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        foreach (var rule in AllowedProblems)
        {
            if (rule.Status == status && string.Equals(rule.Code, code, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool MatchesPath(string path)
    {
        var expectedSegments = Path.Split('/');
        var actualSegments = path.Split('/');
        if (expectedSegments.Length != actualSegments.Length)
        {
            return false;
        }

        for (var index = 0; index < expectedSegments.Length; index++)
        {
            var expected = expectedSegments[index];
            var actual = actualSegments[index];
            var isRouteValue = expected.Length > 2 && expected[0] == '{' && expected[^1] == '}';
            if (isRouteValue ? actual.Length == 0 : !string.Equals(expected, actual, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
