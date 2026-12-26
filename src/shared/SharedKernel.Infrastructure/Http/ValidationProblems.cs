using System.Text.Json;
using ErrorOr;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using ValidationError = FastEndpoints.ProblemDetails.Error;

namespace SharedKernel.Infrastructure.Http;

/// <summary>One public validation contract for request binding, validators and application results.</summary>
public static class ValidationProblems
{
    private const string InvalidRequest = "invalid_request";

    /// <summary>Includes the public validation errors from an application result.</summary>
    /// <param name="errors">Errors with descriptions approved for the caller.</param>
    /// <param name="code">The public problem code.</param>
    /// <param name="status">The HTTP status of the operation's validation failure.</param>
    /// <returns>Problem Details with a list of validation errors.</returns>
    public static ProblemHttpResult FromErrors(
        IEnumerable<Error> errors,
        string code = InvalidRequest,
        int status = StatusCodes.Status400BadRequest)
    {
        ArgumentNullException.ThrowIfNull(errors);
        return Create(code, status, errors.Where(error => error.Type == ErrorType.Validation)
            .Select(error => new ValidationError { Name = "request", Code = error.Code, Reason = error.Description }));
    }

    internal static ProblemDetails FromRequest(IEnumerable<ValidationFailure> failures, int status) =>
        Create(InvalidRequest, status, failures.Select(ToPublicError)).ProblemDetails;

    private static ValidationError ToPublicError(ValidationFailure failure)
    {
        // Only use paths supplied by FluentValidation rules. Binder failures can
        // contain caller-controlled JSON paths, private values or exception text.
        var name = "request";
        var reason = "The supplied value is invalid.";
        if (failure.FormattedMessagePlaceholderValues?.TryGetValue("PropertyPath", out var value) == true
            && value is string { Length: > 0 } path)
        {
            name = path.Contains('-', StringComparison.Ordinal)
                ? path
                : string.Join('.', path.Split('.').Select(JsonNamingPolicy.CamelCase.ConvertName));
            if (string.Equals(failure.ErrorCode, "NotEmptyValidator", StringComparison.Ordinal)
                || string.Equals(failure.ErrorCode, "NotNullValidator", StringComparison.Ordinal))
            {
                reason = char.ToUpperInvariant(name[0]) + name[1..] + " is required.";
            }
        }

        return new ValidationError { Name = name, Reason = reason, Code = InvalidRequest };
    }

    private static ProblemHttpResult Create(string code, int status, IEnumerable<ValidationError> errors)
    {
        var problem = TypedResults.Problem(statusCode: status);
        problem.ProblemDetails.Extensions["code"] = code;
        problem.ProblemDetails.Extensions["errors"] = errors.ToArray();
        return problem;
    }
}
