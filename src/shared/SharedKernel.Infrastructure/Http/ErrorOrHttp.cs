using System.Text.Json.Serialization.Metadata;
using ErrorOr;
using Microsoft.AspNetCore.Http;

namespace SharedKernel.Infrastructure.Http;

/// <summary>Maps handler results to ordinary HTTP results without a custom endpoint base class.</summary>
public static class ErrorOrHttp
{
    /// <summary>Maps success using generated JSON metadata, or errors to standard problem details.</summary>
    /// <typeparam name="T">The response DTO.</typeparam>
    /// <param name="result">The handler result.</param>
    /// <param name="json">Generated response metadata.</param>
    /// <returns>A result usable with FastEndpoints Send.ResultAsync.</returns>
    public static IResult ToHttpResult<T>(this ErrorOr<T> result, JsonTypeInfo<T> json) =>
        result.IsError ? result.ToProblemResult() : TypedResults.Json(result.Value, json);

    /// <summary>Maps errors while allowing an endpoint to choose its own success response.</summary>
    /// <typeparam name="T">The application result type.</typeparam>
    /// <param name="result">The failed handler result.</param>
    /// <returns>Problem Details using the shared validation contract.</returns>
    /// <exception cref="InvalidOperationException">The handler succeeded.</exception>
    public static IResult ToProblemResult<T>(this ErrorOr<T> result)
    {
        if (!result.IsError)
        {
            throw new InvalidOperationException("A successful result cannot be mapped to a problem.");
        }

        if (result.Errors.TrueForAll(error => error.Type == ErrorType.Validation))
        {
            return ValidationProblems.FromErrors(result.Errors);
        }

        var status = result.FirstError.Type switch
        {
            ErrorType.NotFound => StatusCodes.Status404NotFound,
            ErrorType.Conflict => StatusCodes.Status409Conflict,
            ErrorType.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorType.Forbidden => StatusCodes.Status403Forbidden,
            ErrorType.Validation => StatusCodes.Status400BadRequest,
            ErrorType.Failure => StatusCodes.Status500InternalServerError,
            ErrorType.Unexpected => StatusCodes.Status500InternalServerError,
            _ => StatusCodes.Status500InternalServerError,
        };
        return TypedResults.Problem(detail: status == 500 ? null : result.FirstError.Description, statusCode: status, title: status == 500 ? "An unexpected error occurred." : result.FirstError.Code);
    }
}
