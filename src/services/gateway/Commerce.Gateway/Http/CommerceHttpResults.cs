using System.Globalization;
using Microsoft.AspNetCore.Http;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Models;
using Teck.Cloud.Commerce.Gateway.Serialization;

namespace Teck.Cloud.Commerce.Gateway.Http;

/// <summary>Writes only sanitized problem documents.</summary>
public static class CommerceHttpResults
{
    /// <summary>The request item marking a response body authored by the edge itself.</summary>
    internal const string ProblemItemKey = "Commerce.Edge.ProblemWritten";

    private const string ProblemMediaType = "application/problem+json";

    /// <summary>Writes one sanitized problem with the frozen problem content type and no-store rule.</summary>
    /// <param name="http">The current response.</param>
    /// <param name="problem">The published problem.</param>
    /// <returns>The HTTP result.</returns>
    public static IResult WriteProblem(HttpContext http, CommerceProblemView problem)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(problem);
        http.Items[ProblemItemKey] = true;
        http.Response.Headers.CacheControl = "no-store";
        if (problem.Status == StatusCodes.Status503ServiceUnavailable)
        {
            http.Response.Headers.RetryAfter = CommerceProblemFactory
                .RetryAfterSeconds(problem.Status)
                .ToString(CultureInfo.InvariantCulture);
        }

        return TypedResults.Json(problem, CommerceGatewayJsonContext.Default.CommerceProblemView, ProblemMediaType, problem.Status);
    }

    /// <summary>Writes a generated 400 problem for request validation.</summary>
    /// <param name="http">The current response.</param>
    /// <returns>The HTTP result.</returns>
    public static IResult InvalidRequest(HttpContext http) =>
        WriteProblem(http, CommerceProblemFactory.FromCode(CommerceErrorCodes.InvalidRequest));
}
