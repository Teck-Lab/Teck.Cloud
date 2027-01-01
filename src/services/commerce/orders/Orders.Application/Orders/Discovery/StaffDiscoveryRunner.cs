using ErrorOr;
using Teck.Cloud.Commerce.Contracts;

namespace Teck.Cloud.Commerce.Orders.Application.Orders.Discovery;

/// <summary>Shared bounded fan-out and deadline rules for staff discovery requests.</summary>
internal static class StaffDiscoveryRunner
{
    internal const int MaximumConcurrency = 4;
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    internal static Error DependencyUnavailable() =>
        Error.Failure(CommerceErrorCodes.DependencyUnavailable, "A required discovery dependency is unavailable.");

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
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);
        var results = new ErrorOr<T>[source.Count];
        var options = new ParallelOptions { MaxDegreeOfParallelism = MaximumConcurrency, CancellationToken = deadline.Token };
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
