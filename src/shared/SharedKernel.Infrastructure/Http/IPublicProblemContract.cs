using Microsoft.AspNetCore.Http;

namespace SharedKernel.Infrastructure.Http;

/// <summary>Service-owned public problem responses for eligible operations.</summary>
public interface IPublicProblemContract
{
    /// <summary>Maps a recognized exception to the service's frozen public problem, or null for an unexpected failure.</summary>
    /// <param name="exception">The exception raised by the operation.</param>
    /// <param name="requestAborted">Whether the caller aborted the request.</param>
    /// <returns>The public problem result, or null when the failure is unexpected.</returns>
    IResult? ForException(Exception exception, CancellationToken requestAborted);

    /// <summary>Maps an empty authentication or authorization response status to the service's public problem.</summary>
    /// <param name="statusCode">The empty response status code.</param>
    /// <returns>The public problem result, or null to leave the response unchanged.</returns>
    IResult? ForEmptyStatus(int statusCode);
}
