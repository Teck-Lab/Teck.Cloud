using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Maps frozen commerce codes to the Orders host's HTTP problem status.</summary>
internal static class CommerceHttpFailure
{
    /// <summary>Builds the problem response for one stable commerce code.</summary>
    /// <param name="code">The stable code returned by the application.</param>
    /// <returns>The sanitized problem response.</returns>
    internal static IResult Result(string code)
    {
        var status = code switch
        {
            CommerceErrorCodes.InvalidRequest => StatusCodes.Status400BadRequest,
            CommerceErrorCodes.Unauthenticated => StatusCodes.Status401Unauthorized,
            CommerceErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
            CommerceErrorCodes.NotFound => StatusCodes.Status404NotFound,
            CommerceErrorCodes.IdempotencyConflict => StatusCodes.Status409Conflict,
            CommerceErrorCodes.StaleRevision => StatusCodes.Status409Conflict,
            CommerceErrorCodes.InvalidTransition => StatusCodes.Status409Conflict,
            CommerceErrorCodes.UnsupportedOption => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status503ServiceUnavailable,
        };
        return Results.Json(
            new { type = "https://api.teck.cloud/problems/" + code, title = code, status, code },
            contentType: "application/problem+json",
            statusCode: status);
    }
}
