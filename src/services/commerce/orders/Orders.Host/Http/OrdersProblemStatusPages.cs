using System.Data.Common;
using Microsoft.Kiota.Abstractions;
using SharedKernel.Infrastructure.MultiTenancy;
using StackExchange.Redis;
using ZiggyCreatures.Caching.Fusion;

namespace Teck.Cloud.Commerce.Orders.Host.Http;

/// <summary>Supplies frozen Problem Details for Orders HTTP framework and dependency failures.</summary>
public static class OrdersProblemStatusPages
{
    /// <summary>Adds problem documents for bare Orders v1 authentication and authorization denials.</summary>
    /// <param name="app">The application pipeline.</param>
    /// <returns>The pipeline.</returns>
    public static IApplicationBuilder UseOrdersProblemStatusPages(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseStatusCodePages(async context =>
        {
            var http = context.HttpContext;
            if (!IsMatchedV1Request(http))
            {
                return;
            }

            var status = http.Response.StatusCode;
            if (status is not (StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden))
            {
                return;
            }

            await OrderProblems.ForStatus(status).ExecuteAsync(http).ConfigureAwait(false);
        });
    }

    /// <summary>Maps known Orders dependency failures to the sanitized 503 Problem Details contract.</summary>
    /// <param name="app">The application pipeline.</param>
    /// <returns>The pipeline.</returns>
    public static IApplicationBuilder UseOrdersDependencyFailurePages(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(async (http, next) =>
        {
            if (!IsMatchedV1Request(http))
            {
                await next(http).ConfigureAwait(false);
                return;
            }

            try
            {
                await next(http).ConfigureAwait(false);
            }
            catch (Exception exception) when (!http.Response.HasStarted && IsDependencyFailure(exception, http.RequestAborted))
            {
                await OrderProblems.DependencyUnavailable().ExecuteAsync(http).ConfigureAwait(false);
            }
        });
    }

    private static bool IsMatchedV1Request(HttpContext http) =>
        http.GetEndpoint() is not null
        && http.Request.Path.StartsWithSegments("/v1", StringComparison.OrdinalIgnoreCase);

    private static bool IsDependencyFailure(Exception exception, CancellationToken requestAborted) =>
        IsRecognizedDependencyException(exception, requestAborted);

    private static bool IsRecognizedDependencyException(Exception exception, CancellationToken requestAborted) =>
        exception switch
        {
            BadHttpRequestException => false,
            OperationCanceledException => !requestAborted.IsCancellationRequested,
            AggregateException aggregate => aggregate.InnerExceptions.Any(inner => IsRecognizedDependencyException(inner, requestAborted)),
            DbException
                or HttpRequestException
                or IOException
                or TimeoutException
                or ApiException
                or RedisException
                or TenantDirectoryUnavailableException
                or FusionCacheBackplaneException
                or FusionCacheDistributedCacheException
                or FusionCacheDistributedLockerException
                or FusionCacheSerializationException => true,
            _ => exception.InnerException is not null
                && IsRecognizedDependencyException(exception.InnerException, requestAborted),
        };
}
