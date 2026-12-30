using System.Net;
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (IsDirectoryFailure(exception))
        {
            throw new TenantDirectoryUnavailableException("The tenant directory is unavailable.", exception);
        }
    }

    private static bool IsDirectoryFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is TenantDirectoryUnavailableException
                or IOException
                or HttpRequestException
                or TimeoutException
                or OperationCanceledException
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

    private static bool IsUpstreamUnavailable(ApiException exception) =>
        exception.ResponseStatusCode is (>= 500 and <= 599) or (int)HttpStatusCode.RequestTimeout;
}
