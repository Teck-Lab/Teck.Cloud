using Microsoft.AspNetCore.Http;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Http;
using Yarp.ReverseProxy.Forwarder;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Sanitizes YARP forwarder failures.</summary>
internal static class CommerceEdgeProxyMiddleware
{
    /// <summary>Maps transport failures to the frozen Problem.</summary>
    /// <param name="context">The current edge request.</param>
    /// <param name="next">The next pipeline stage.</param>
    /// <returns>The pipeline task.</returns>
    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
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
