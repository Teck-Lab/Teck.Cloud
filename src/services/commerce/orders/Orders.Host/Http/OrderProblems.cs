using ErrorOr;
using Microsoft.AspNetCore.Http.HttpResults;
using SharedKernel.Infrastructure.Http;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Owns the public Orders status and code decisions.</summary>
internal static class OrderProblems
{
    internal static ProblemHttpResult ForStatus(int status) =>
        status switch
        {
            StatusCodes.Status401Unauthorized => Problem(CommerceErrorCodes.Unauthenticated, status),
            StatusCodes.Status403Forbidden => Problem(CommerceErrorCodes.Forbidden, status),
            _ => throw new ArgumentOutOfRangeException(nameof(status)),
        };

    internal static ProblemHttpResult DependencyUnavailable() =>
        Problem(CommerceErrorCodes.DependencyUnavailable, StatusCodes.Status503ServiceUnavailable);

    internal static ProblemHttpResult From(IReadOnlyList<Error> errors)
    {
        var code = errors[0].Code;
        return code switch
        {
            CommerceErrorCodes.InvalidRequest => ValidationProblems.FromErrors(errors.Where(IsPublicValidation), code, StatusCodes.Status400BadRequest),
            CommerceErrorCodes.Unauthenticated => Problem(code, StatusCodes.Status401Unauthorized),
            CommerceErrorCodes.Forbidden => Problem(code, StatusCodes.Status403Forbidden),
            CommerceErrorCodes.NotFound => Problem(code, StatusCodes.Status404NotFound),
            CommerceErrorCodes.IdempotencyConflict or CommerceErrorCodes.StaleRevision or CommerceErrorCodes.InvalidTransition =>
                Problem(code, StatusCodes.Status409Conflict),
            CommerceErrorCodes.UnsupportedOption => ValidationProblems.FromErrors(errors.Where(IsPublicValidation), code, StatusCodes.Status422UnprocessableEntity),
            _ => Problem(CommerceErrorCodes.DependencyUnavailable, StatusCodes.Status503ServiceUnavailable),
        };
    }

    private static bool IsPublicValidation(Error error) =>
        string.Equals(error.Code, CommerceErrorCodes.InvalidRequest, StringComparison.Ordinal)
        || string.Equals(error.Code, CommerceErrorCodes.UnsupportedOption, StringComparison.Ordinal);

    private static ProblemHttpResult Problem(string code, int status)
    {
        var problem = TypedResults.Problem(statusCode: status);
        problem.ProblemDetails.Extensions["code"] = code;
        return problem;
    }
}
