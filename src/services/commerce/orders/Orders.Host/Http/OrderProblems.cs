using ErrorOr;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http.HttpResults;
using Teck.Cloud.Commerce.Contracts;
using ValidationError = FastEndpoints.ProblemDetails.Error;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Preserves the gateway's status/code contract and exposes only public validation errors.</summary>
internal static class OrderProblems
{
    internal static ProblemHttpResult InvalidRequest(IEnumerable<ValidationFailure> failures) =>
        Problem(CommerceErrorCodes.InvalidRequest, StatusCodes.Status400BadRequest, failures.Select(ToPublicError));

    internal static ProblemHttpResult From(IReadOnlyList<Error> errors)
    {
        var code = errors[0].Code;
        return code switch
        {
            CommerceErrorCodes.InvalidRequest => Problem(code, StatusCodes.Status400BadRequest, ValidationErrors(errors)),
            CommerceErrorCodes.Unauthenticated => Problem(code, StatusCodes.Status401Unauthorized),
            CommerceErrorCodes.Forbidden => Problem(code, StatusCodes.Status403Forbidden),
            CommerceErrorCodes.NotFound => Problem(code, StatusCodes.Status404NotFound),
            CommerceErrorCodes.IdempotencyConflict or CommerceErrorCodes.StaleRevision or CommerceErrorCodes.InvalidTransition =>
                Problem(code, StatusCodes.Status409Conflict),
            CommerceErrorCodes.UnsupportedOption => Problem(code, StatusCodes.Status422UnprocessableEntity, ValidationErrors(errors)),
            _ => Problem(CommerceErrorCodes.DependencyUnavailable, StatusCodes.Status503ServiceUnavailable),
        };
    }

    private static IEnumerable<ValidationError> ValidationErrors(IReadOnlyList<Error> errors) =>
        errors.Where(error => error.Type == ErrorType.Validation &&
                (string.Equals(error.Code, CommerceErrorCodes.InvalidRequest, StringComparison.Ordinal) ||
                 string.Equals(error.Code, CommerceErrorCodes.UnsupportedOption, StringComparison.Ordinal)))
            .Select(error => new ValidationError { Name = "request", Code = error.Code, Reason = error.Description });

    private static ValidationError ToPublicError(ValidationFailure failure)
    {
        // Binding failures can contain raw JSON paths, header values and exception messages.
        var field = failure.PropertyName switch
        {
            "Limit" or "limit" => "limit",
            "OrderId" or "orderId" => "orderId",
            "IdempotencyKey" or "Idempotency-Key" => "Idempotency-Key",
            "basketRevision" => "basketRevision",
            "Decision" => "decision",
            "Reason" => "reason",
            "ExpectedRevision" => "expectedRevision",
            "PlacementId" => "placementId",
            "EvidenceReference" => "evidenceReference",
            "Selection.OfferId" => "selection.offerId",
            _ => "request",
        };
        return new ValidationError { Name = field, Reason = "The supplied value is invalid.", Code = CommerceErrorCodes.InvalidRequest };
    }

    private static ProblemHttpResult Problem(string code, int status, IEnumerable<ValidationError>? errors = null)
    {
        var problem = TypedResults.Problem(statusCode: status);
        problem.ProblemDetails.Extensions["code"] = code;
        if (errors is not null)
        {
            problem.ProblemDetails.Extensions["errors"] = errors.ToArray();
        }

        return problem;
    }
}
