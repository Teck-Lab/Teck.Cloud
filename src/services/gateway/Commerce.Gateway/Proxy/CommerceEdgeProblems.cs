using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Http;
using Teck.Cloud.Commerce.Gateway.Models;
using Teck.Cloud.Commerce.Gateway.Serialization;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Writes exactly one sanitized edge problem and marks the response as edge-authored.</summary>
internal static class CommerceEdgeProblems
{
    private const string ProblemMediaType = "application/problem+json";

    /// <summary>Writes the frozen problem body with its status, no-store cache rule and Retry-After.</summary>
    /// <param name="context">The current edge request.</param>
    /// <param name="problem">The sanitized problem to publish.</param>
    /// <returns>The write task.</returns>
    internal static async Task WriteAsync(HttpContext context, CommerceProblemView problem)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(problem);
        context.Items[CommerceHttpResults.ProblemItemKey] = true;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(problem, CommerceGatewayJsonContext.Default.CommerceProblemView);
        var response = context.Response;
        response.StatusCode = problem.Status;
        response.ContentType = ProblemMediaType;
        response.ContentLength = bytes.Length;
        response.Headers.CacheControl = "no-store";
        _ = response.Headers.Remove(HeaderNames.ContentEncoding);
        _ = response.Headers.Remove(HeaderNames.TransferEncoding);
        _ = response.Headers.Remove(HeaderNames.Location);
        if (problem.Status == StatusCodes.Status503ServiceUnavailable)
        {
            response.Headers.RetryAfter = CommerceProblemFactory.RetryAfterSeconds(problem.Status).ToString(CultureInfo.InvariantCulture);
        }

        await response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }
}
