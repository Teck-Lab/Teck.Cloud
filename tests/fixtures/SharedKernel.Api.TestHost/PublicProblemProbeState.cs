namespace SharedKernel.Api.TestHost;

/// <summary>Synchronizes the cancellation probe's server-side entry and completion with its test.</summary>
public sealed class PublicProblemProbeState
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable VSTHRD003 // Test-owned signals awaited only under bounded deadlines.
    /// <summary>Gets a task completed after the cancellation probe enters its handler.</summary>
    public Task Entered => _entered.Task;

    /// <summary>Gets a task completed after the cancellation probe observes cancellation.</summary>
    public Task Completed => _completed.Task;
#pragma warning restore VSTHRD003

    internal void RecordEntered() => _ = _entered.TrySetResult();

    internal void RecordCompleted() => _ = _completed.TrySetResult();
}
