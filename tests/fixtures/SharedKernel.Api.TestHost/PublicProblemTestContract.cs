using Microsoft.AspNetCore.Http.HttpResults;
using SharedKernel.Infrastructure.Http;

namespace SharedKernel.Api.TestHost;

/// <summary>Fixture policy for the shared public-operation exception and empty-auth handling.</summary>
public sealed class PublicProblemTestContract : IPublicProblemContract
{
    /// <inheritdoc/>
    public IResult? ForException(Exception exception, CancellationToken requestAborted) =>
        exception is PublicProblemDependencyException
            ? Problem(StatusCodes.Status503ServiceUnavailable, "dependency_unavailable")
            : null;

    /// <inheritdoc/>
    public IResult? ForEmptyStatus(int statusCode) =>
        statusCode switch
        {
            StatusCodes.Status401Unauthorized => Problem(statusCode, "unauthenticated"),
            StatusCodes.Status403Forbidden => Problem(statusCode, "forbidden"),
            _ => null,
        };

    private static ProblemHttpResult Problem(int statusCode, string code)
    {
        var problem = TypedResults.Problem(statusCode: statusCode);
        problem.ProblemDetails.Extensions["code"] = code;
        return problem;
    }
}
