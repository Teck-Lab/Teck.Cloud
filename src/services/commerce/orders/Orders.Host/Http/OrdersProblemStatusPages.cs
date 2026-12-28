using System.Data.Common;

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
            if (!http.Request.Path.StartsWithSegments("/v1", StringComparison.Ordinal))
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
            if (!http.Request.Path.StartsWithSegments("/v1", StringComparison.Ordinal))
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

    private static bool IsDependencyFailure(Exception exception, CancellationToken requestAborted) =>
        exception switch
        {
            OperationCanceledException => !requestAborted.IsCancellationRequested,
            HttpRequestException or IOException or TimeoutException or DbException => true,
            InvalidOperationException invalid when invalid.Message.StartsWith("Tenant ", StringComparison.Ordinal)
                || invalid.Message.Contains("Keycloak returned", StringComparison.Ordinal) => true,
            _ => IsKnownDependencyType(exception),
        };

    private static bool IsKnownDependencyType(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var name = current.GetType().FullName;
            if (string.Equals(name, "Microsoft.Kiota.Abstractions.ApiException", StringComparison.Ordinal)
                || string.Equals(name, "StackExchange.Redis.RedisException", StringComparison.Ordinal)
                || string.Equals(name, "StackExchange.Redis.RedisTimeoutException", StringComparison.Ordinal)
                || string.Equals(name, "ZiggyCreatures.Caching.Fusion.FusionCacheException", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
