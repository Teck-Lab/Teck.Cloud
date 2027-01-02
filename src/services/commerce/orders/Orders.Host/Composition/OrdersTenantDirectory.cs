using System.Net;
using System.Runtime.ExceptionServices;
using Microsoft.Kiota.Abstractions;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using StackExchange.Redis;
using ZiggyCreatures.Caching.Fusion;

namespace Teck.Cloud.Commerce.Orders.Host.Composition;

/// <summary>Classifies known tenant-directory cache and I/O failures for Orders.</summary>
/// <param name="inner">The configured tenant directory.</param>
internal sealed class OrdersTenantDirectory(ITenantDirectory inner) : ITenantDirectory
{
    /// <inheritdoc/>
    public async Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
    {
        try
        {
            return await inner.IsActiveAsync(tenantId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (FindCallerCancellation(exception, cancellationToken) is { } cancellation)
            {
                ExceptionDispatchInfo.Capture(cancellation).Throw();
            }

            if (IsDirectoryFailure(exception))
            {
                throw new TenantDirectoryUnavailableException("The tenant directory is unavailable.", exception);
            }

            throw;
        }
    }

    private static OperationCanceledException? FindCallerCancellation(Exception exception, CancellationToken cancellationToken)
    {
        OperationCanceledException? fallback = null;
        foreach (var current in SelfAndInners(exception))
        {
            if (current is not OperationCanceledException cancellation)
            {
                continue;
            }

            if (cancellation.CancellationToken == cancellationToken)
            {
                return cancellation;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                fallback ??= cancellation;
            }
        }

        return fallback;
    }

    private static bool IsDirectoryFailure(Exception exception)
    {
        foreach (var current in SelfAndInners(exception))
        {
            if (current is TenantDirectoryUnavailableException
                or IOException
                or HttpRequestException
                or TimeoutException
                or FusionCacheBackplaneException
                or FusionCacheDistributedCacheException
                or FusionCacheDistributedLockerException
                or FusionCacheSerializationException
                or RedisException
                || (current is ApiException api && IsUpstreamUnavailable(api)))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<Exception> SelfAndInners(Exception exception)
    {
        yield return exception;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                foreach (var nested in SelfAndInners(inner))
                {
                    yield return nested;
                }
            }

            yield break;
        }

        if (exception.InnerException is { } innerException)
        {
            foreach (var nested in SelfAndInners(innerException))
            {
                yield return nested;
            }
        }
    }

    private static bool IsUpstreamUnavailable(ApiException exception) =>
        exception.ResponseStatusCode is (>= 500 and <= 599) or (int)HttpStatusCode.RequestTimeout
            or (int)HttpStatusCode.Unauthorized
            or (int)HttpStatusCode.Forbidden;
}
