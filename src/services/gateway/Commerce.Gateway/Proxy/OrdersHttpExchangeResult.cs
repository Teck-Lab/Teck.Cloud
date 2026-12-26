using Teck.Cloud.Commerce.Gateway.Models;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>One delegated Orders exchange result; the token is never logged or cached.</summary>
internal readonly struct OrdersHttpExchangeResult
{
    private OrdersHttpExchangeResult(string? accessToken, CommerceProblemView? problem)
    {
        AccessToken = accessToken;
        Problem = problem;
    }

    /// <summary>Gets the delegated bearer token on success; otherwise null.</summary>
    internal string? AccessToken { get; }

    /// <summary>Gets the sanitized edge problem on failure; otherwise null.</summary>
    internal CommerceProblemView? Problem { get; }

    /// <summary>Creates a successful exchange result.</summary>
    /// <param name="accessToken">The delegated bearer token.</param>
    /// <returns>The success result.</returns>
    internal static OrdersHttpExchangeResult Success(string accessToken) => new(accessToken, problem: null);

    /// <summary>Creates a failed exchange result.</summary>
    /// <param name="problem">The sanitized edge problem.</param>
    /// <returns>The failed result.</returns>
    internal static OrdersHttpExchangeResult Failure(CommerceProblemView problem) => new(accessToken: null, problem);
}
