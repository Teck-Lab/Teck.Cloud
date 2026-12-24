using Microsoft.AspNetCore.Http;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Http;
using Yarp.ReverseProxy.Forwarder;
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
            await CommerceHttpResults.WriteProblemAsync(context, CommerceProblemFactory.FromCode(CommerceErrorCodes.NotFound)).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);

        if (context.RequestAborted.IsCancellationRequested
            || context.Features.Get<IForwarderErrorFeature>() is null
            || context.Response.HasStarted)
        {
            return;
        }

        var problem = context.Response.StatusCode == StatusCodes.Status400BadRequest
            ? CommerceProblemFactory.FromCode(CommerceErrorCodes.InvalidRequest)
            : CommerceProblemFactory.DependencyUnavailable();
        await CommerceHttpResults.WriteProblemAsync(context, problem).ConfigureAwait(false);
    }
}
