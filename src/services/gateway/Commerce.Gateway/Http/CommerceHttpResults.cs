using System.Globalization;
using Microsoft.AspNetCore.Http;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Models;
using Teck.Cloud.Commerce.Gateway.Serialization;

namespace Teck.Cloud.Commerce.Gateway.Http;

/// <summary>Writes only sanitized problem documents.</summary>
public static class CommerceHttpResults
{
    private const string ProblemMediaType = "application/problem+json";

    /// <summary>Writes one sanitized problem with the frozen problem content type and no-store rule.</summary>
    /// <param name="http">The current response.</param>
    /// <param name="problem">The published problem.</param>
    /// <returns>The response write task.</returns>
    public static Task WriteProblemAsync(HttpContext http, CommerceProblemView problem)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(problem);
        http.Response.Headers.CacheControl = "no-store";
        if (problem.Status == StatusCodes.Status503ServiceUnavailable)
        {
            http.Response.Headers.RetryAfter = CommerceProblemFactory
                .RetryAfterSeconds(problem.Status)
                .ToString(CultureInfo.InvariantCulture);
        }

        return TypedResults.Json(problem, CommerceGatewayJsonContext.Default.CommerceProblemView, ProblemMediaType, problem.Status).ExecuteAsync(http);
    }
}
