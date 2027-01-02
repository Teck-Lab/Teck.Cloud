using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Serilog.Context;

namespace SharedKernel.Infrastructure.Http;

/// <summary>Translates failures for metadata-selected public operations without rewriting transport responses.</summary>
/// <param name="contract">The service-owned public problem policy.</param>
/// <param name="logger">The host logger for unexpected failures.</param>
internal sealed class PublicProblemExceptionHandler(
    IPublicProblemContract contract,
    ILogger<PublicProblemExceptionHandler> logger) : IExceptionHandler
{
    internal const string TenantTraceExcludedProperty = "TenantTraceExcluded";

    private static readonly Action<ILogger, string, Exception?> LogUnhandled =
        LoggerMessage.Define<string>(
            LogLevel.Error,
            new EventId(1, "UnhandledPublicOperationException"),
            "Unhandled exception while serving a public operation. TraceId: {TraceId}");

    /// <inheritdoc/>
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(exception);
        if (!IsPublicOperation(httpContext) || httpContext.Response.HasStarted)
        {
            return false;
        }

        if (exception is BadHttpRequestException badRequest)
        {
            // Kestrel's status for malformed or oversized request transport remains the caller-facing outcome.
            httpContext.Response.StatusCode = badRequest.StatusCode;
            return true;
        }

        if (httpContext.RequestAborted.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            // Caller or host cancellation keeps transport ownership; never synthesize a dependency or defect body.
            return true;
        }

        var problem = contract.ForException(exception, httpContext.RequestAborted);
        if (problem is not null)
        {
            await problem.ExecuteAsync(httpContext).ConfigureAwait(false);
            return true;
        }

        var traceId = Activity.Current?.Id ?? httpContext.TraceIdentifier;
        using (LogContext.PushProperty(TenantTraceExcludedProperty, value: true, destructureObjects: false))
        {
            LogUnhandled(logger, traceId, null);
        }

        var unexpected = TypedResults.Problem(statusCode: StatusCodes.Status500InternalServerError);
        unexpected.ProblemDetails.Extensions["traceId"] = traceId;
        await unexpected.ExecuteAsync(httpContext).ConfigureAwait(false);
        return true;
    }

    private static bool IsPublicOperation(HttpContext httpContext)
    {
        // ASP.NET clears route state during exception dispatch; retain the original endpoint from the feature.
        var endpoint = httpContext.Features.Get<IExceptionHandlerFeature>()?.Endpoint ?? httpContext.GetEndpoint();
        return endpoint?.Metadata.GetMetadata<PublicOperationMetadata>() is not null;
    }
}
