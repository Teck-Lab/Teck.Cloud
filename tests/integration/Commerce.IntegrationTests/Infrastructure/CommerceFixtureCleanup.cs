using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Builder;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Unwinds owned fixture resources without losing the originating failure.</summary>
internal static class CommerceFixtureCleanup
{
    internal static ValueTask DisposeAsync(params IAsyncDisposable?[] resources) => DisposeCoreAsync(primaryFailure: null, resources);

    internal static ValueTask AfterFailureAsync(Exception failure, params IAsyncDisposable?[] resources) =>
        DisposeCoreAsync(failure, resources);

    internal static async Task StopAndDisposeAsync(WebApplication application, CancellationToken cancellationToken)
    {
        Exception? stopFailure = null;
        Exception? disposalFailure = null;
        try
        {
            await application.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            stopFailure = failure;
        }
        finally
        {
            try
            {
                await application.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                disposalFailure = failure;
            }
        }

        if (stopFailure is not null && disposalFailure is not null)
        {
            throw new AggregateException(stopFailure, disposalFailure);
        }

        if ((stopFailure ?? disposalFailure) is { } failureToRethrow)
        {
            ExceptionDispatchInfo.Throw(failureToRethrow);
        }
    }

    private static async ValueTask DisposeCoreAsync(Exception? primaryFailure, IAsyncDisposable?[] resources)
    {
        List<Exception>? cleanupFailures = null;
        foreach (var resource in resources)
        {
            if (resource is null)
            {
                continue;
            }

            try
            {
                await resource.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                (cleanupFailures ??= []).Add(failure);
            }
        }

        if (cleanupFailures is null)
        {
            return;
        }

        if (primaryFailure is not null)
        {
            cleanupFailures.Insert(0, primaryFailure);
        }
        else if (cleanupFailures.Count == 1)
        {
            ExceptionDispatchInfo.Throw(cleanupFailures[0]);
        }

        throw new AggregateException(cleanupFailures);
    }
}
