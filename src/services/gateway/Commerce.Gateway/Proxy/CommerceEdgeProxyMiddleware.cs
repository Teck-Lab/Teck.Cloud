using Microsoft.AspNetCore.Http;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Http;
using Yarp.ReverseProxy.Model;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Rejects inexact route matches and sanitizes YARP forwarder failures.</summary>
internal static class CommerceEdgeProxyMiddleware
{
    /// <summary>Admits only the exact frozen route and maps transport failures to the frozen Problem.</summary>
    /// <param name="context">The current edge request.</param>
    /// <param name="next">The next pipeline stage.</param>
    /// <returns>The pipeline task.</returns>
    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        if (context.GetEndpoint()?.Metadata.GetMetadata<RouteModel>() is { } proxyRoute
            && CommerceEdgeRouteTable.Find(proxyRoute.Config.RouteId)?.MatchesRequest(context) != true)
        {
            await CommerceEdgeProblems.WriteAsync(context, CommerceProblemFactory.FromCode(CommerceErrorCodes.NotFound)).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
        await MapForwarderFailureAsync(context).ConfigureAwait(false);
    }

    private static async Task MapForwarderFailureAsync(HttpContext context)
    {
        if (context.RequestAborted.IsCancellationRequested
            || context.Items.ContainsKey(CommerceHttpResults.ProblemItemKey)
            || context.Response.HasStarted)
        {
            return;
        }

        var problem = context.Response.StatusCode switch
        {
            StatusCodes.Status400BadRequest => CommerceProblemFactory.FromCode(CommerceErrorCodes.InvalidRequest),
            StatusCodes.Status408RequestTimeout
                or StatusCodes.Status502BadGateway
                or StatusCodes.Status503ServiceUnavailable
                or StatusCodes.Status504GatewayTimeout => CommerceProblemFactory.DependencyUnavailable(),
            _ => null,
        };
        if (problem is not null)
        {
            await CommerceEdgeProblems.WriteAsync(context, problem).ConfigureAwait(false);
        }
    }
}
