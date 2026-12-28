using ErrorOr;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;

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

    internal static Task<ErrorOr<IReadOnlyList<StaffOrganization>>> ResolveActiveOrganizationsAsync(
        IStaffOrganizationDirectory directory,
        IReadOnlyList<string> grantedTenantIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(grantedTenantIds);
        return ResolveActiveOrganizationsCoreAsync(directory, grantedTenantIds, cancellationToken);
    }

    private static async Task<ErrorOr<IReadOnlyList<T>>> RunBoundedCoreAsync<TSource, T>(
        IReadOnlyList<TSource> source,
        Func<TSource, CancellationToken, Task<ErrorOr<T>>> action,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Deadline);
        var width = Math.Min(MaximumConcurrency, source.Count);
        using var gate = new SemaphoreSlim(width, width);
        var results = new ErrorOr<T>[source.Count];
        var tasks = new Task[source.Count];
        for (var index = 0; index < source.Count; index++)
        {
            tasks[index] = RunOneAsync(gate, results, index, source[index], action, deadline.Token, cancellationToken);
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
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

    private static async Task RunOneAsync<TSource, T>(
        SemaphoreSlim gate,
        ErrorOr<T>[] results,
        int position,
        TSource item,
        Func<TSource, CancellationToken, Task<ErrorOr<T>>> action,
        CancellationToken deadlineToken,
        CancellationToken requestToken)
    {
        try
        {
            await gate.WaitAsync(deadlineToken).ConfigureAwait(false);
            try
            {
                results[position] = await action(item, deadlineToken).ConfigureAwait(false);
            }
            finally
            {
                _ = gate.Release();
            }
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            results[position] = DependencyUnavailable();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            results[position] = DependencyUnavailable();
        }
    }

    private static async Task<ErrorOr<IReadOnlyList<StaffOrganization>>> ResolveActiveOrganizationsCoreAsync(
        IStaffOrganizationDirectory directory,
        IReadOnlyList<string> grantedTenantIds,
        CancellationToken cancellationToken)
    {
        var resolved = await RunBoundedAsync(
            grantedTenantIds,
            directory.FindAsync,
            cancellationToken).ConfigureAwait(false);
        return resolved.IsError
            ? DependencyUnavailable()
            : resolved.Value
                .OfType<StaffOrganization>()
                .OrderBy(static organization => organization.TenantId, StringComparer.Ordinal)
                .ToArray();
    }
}
