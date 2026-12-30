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

    private static bool IsDirectoryFailure(Exception exception) =>
        exception is TenantDirectoryUnavailableException
            or IOException
            or FusionCacheBackplaneException
            or FusionCacheDistributedCacheException
            or FusionCacheDistributedLockerException
            or FusionCacheSerializationException
            or RedisException
        || ContainsKnownCacheFailure(exception);

    private static bool ContainsKnownCacheFailure(Exception exception)
    {
        var inner = exception.InnerException;
        while (inner is not null)
        {
            if (inner is TenantDirectoryUnavailableException
                or FusionCacheBackplaneException
                or FusionCacheDistributedCacheException
                or FusionCacheDistributedLockerException
                or FusionCacheSerializationException
                or RedisException)
            {
                return true;
            }

            inner = inner.InnerException;
        }

        return false;
    }
}
