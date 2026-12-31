using SharedKernel.Core.MultiTenancy;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>Test-owned directory with call counting and controllable inactive/transient failures.</summary>
internal sealed class ControllableTenantDirectory : ITenantDirectory
{
    private readonly Lock _gate = new();
#pragma warning disable IDE0028 // Each collection requires an ordinal comparer.
    private readonly Dictionary<string, int> _calls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<Exception>> _failures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inactive = new(StringComparer.Ordinal);
#pragma warning restore IDE0028

    /// <inheritdoc/>
    public Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Exception? failure = null;
        bool active;
        lock (_gate)
        {
            _calls[tenantId] = _calls.GetValueOrDefault(tenantId) + 1;
            if (_inactive.Contains(tenantId))
            {
                active = false;
            }
            else if (_failures.TryGetValue(tenantId, out var queue) && queue.Count > 0)
            {
                failure = queue.Dequeue();
                active = false;
            }
            else
            {
                active = true;
            }
        }

        return failure is not null ? throw failure : Task.FromResult(active);
    }

    internal void FailNext(Guid tenantId, int count, Func<Exception> failure)
    {
        var key = tenantId.ToString("D");
        lock (_gate)
        {
            if (!_failures.TryGetValue(key, out var queue))
            {
                queue = new Queue<Exception>();
                _failures[key] = queue;
            }

            for (var index = 0; index < count; index++)
            {
                queue.Enqueue(failure());
            }
        }
    }

    internal void SetInactive(Guid tenantId)
    {
        lock (_gate)
        {
            _ = _inactive.Add(tenantId.ToString("D"));
        }
    }

    internal int Calls(Guid tenantId)
    {
        var key = tenantId.ToString("D");
        lock (_gate)
        {
            return _calls.GetValueOrDefault(key);
        }
    }
}
