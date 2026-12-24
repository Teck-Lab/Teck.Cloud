using ErrorOr;
using Microsoft.AspNetCore.Http.HttpResults;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>The gateway matches the stable commerce code and status before forwarding a problem.</summary>
internal static class OrderProblems
{
    internal static ProblemHttpResult InvalidRequest() => Problem(CommerceErrorCodes.InvalidRequest, StatusCodes.Status400BadRequest);

    internal static ProblemHttpResult From(Error error) => error.Code switch
    {
        CommerceErrorCodes.InvalidRequest => InvalidRequest(),
        CommerceErrorCodes.Unauthenticated => Problem(error.Code, StatusCodes.Status401Unauthorized),
        CommerceErrorCodes.Forbidden => Problem(error.Code, StatusCodes.Status403Forbidden),
        CommerceErrorCodes.NotFound => Problem(error.Code, StatusCodes.Status404NotFound),
        CommerceErrorCodes.IdempotencyConflict or CommerceErrorCodes.StaleRevision or CommerceErrorCodes.InvalidTransition =>
            Problem(error.Code, StatusCodes.Status409Conflict),
        CommerceErrorCodes.UnsupportedOption => Problem(error.Code, StatusCodes.Status422UnprocessableEntity),
        _ => Problem(CommerceErrorCodes.DependencyUnavailable, StatusCodes.Status503ServiceUnavailable),
    };

    private static ProblemHttpResult Problem(string code, int status) =>
        TypedResults.Problem(statusCode: status, extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}
