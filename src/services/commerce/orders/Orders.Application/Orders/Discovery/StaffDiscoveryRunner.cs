using ErrorOr;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Discovery;

/// <summary>Shared bounded fan-out and deadline rules for staff discovery requests.</summary>
internal static class StaffDiscoveryRunner
{
    internal const int MaximumConcurrency = 4;
    internal static readonly TimeSpan Deadline = StaffDiscoveryLimits.Deadline;

    internal static Error DependencyUnavailable() =>
        Error.Failure(CommerceErrorCodes.DependencyUnavailable, "A required discovery dependency is unavailable.");

    /// <summary>Runs one discovery operation under the shared deadline, including directory enumeration.</summary>
    /// <typeparam name="T">The operation result type.</typeparam>
    /// <param name="action">The discovery operation.</param>
    /// <param name="cancellationToken">The caller cancellation token.</param>
    /// <returns>The operation result, or one sanitized dependency error after the shared deadline.</returns>
    internal static async Task<ErrorOr<T>> RunAsync<T>(
        Func<CancellationToken, Task<ErrorOr<T>>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);
        try
        {
            return await action(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return DependencyUnavailable();
        }
    }

    internal static Task<ErrorOr<IReadOnlyList<T>>> RunBoundedAsync<TSource, T>(
        IReadOnlyList<TSource> source,
        Func<TSource, CancellationToken, Task<ErrorOr<T>>> action,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(action);
        return source.Count == 0
            ? Task.FromResult<ErrorOr<IReadOnlyList<T>>>(Array.Empty<T>())
            : RunBoundedCoreAsync(source, action, cancellationToken);
    }

    private static async Task<ErrorOr<IReadOnlyList<T>>> RunBoundedCoreAsync<TSource, T>(
        IReadOnlyList<TSource> source,
        Func<TSource, CancellationToken, Task<ErrorOr<T>>> action,
        CancellationToken cancellationToken)
    {
        var results = new ErrorOr<T>[source.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = MaximumConcurrency, CancellationToken = cancellationToken };
        try
        {
            await Parallel.ForEachAsync(Enumerable.Range(0, source.Count), options, async (index, token) =>
                results[index] = await action(source[index], token).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return DependencyUnavailable();
        }

        var values = new T[source.Count];
        for (var index = 0; index < results.Length; index++)
        {
            if (results[index].IsError)
            {
                return DependencyUnavailable();
            }

            values[index] = results[index].Value;
        }

        return values;
    }
}
