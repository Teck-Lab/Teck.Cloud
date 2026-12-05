using System.Threading.Tasks.Sources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Teck.Cloud.Commerce.Orders.Application.Orders.Settings;
using Teck.Cloud.Commerce.Orders.Host.Workers;
using Teck.Cloud.Commerce.Orders.Infrastructure.Work;
using Xunit;

namespace Commerce.IntegrationTests.Tests;

/// <summary>Verifies shutdown cannot outrun an in-flight reconciliation scan scope's asynchronous disposal.</summary>
public sealed class ProviderReconciliationWorkerLifecycleTests
{
    /// <summary>A failed scan must be awaited through scope disposal before host shutdown can finish.</summary>
    /// <returns>The lifecycle verification task.</returns>
    [Fact]
    public async Task StopWaitsForInFlightScopeDisposalAfterScanFailure()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));

        var scanFailure = new InvalidOperationException("The provider reconciliation scan failed before SQL.");
        var oracle = new LifecycleOracle();
        var probeGate = new ProbeGate();
        var services = new ServiceCollection();
        _ = services.AddScoped(_ => new ScopeProbe(probeGate));
        _ = services.AddScoped<ReconciliationJobStore>(provider =>
        {
            _ = provider.GetRequiredService<ScopeProbe>();
            throw scanFailure;
        });

        var root = services.BuildServiceProvider();
        var scopeFactory = new CountingScopeFactory(root.GetRequiredService<IServiceScopeFactory>(), oracle);
        Task? stopTask = null;
        Exception? primaryFailure = null;
        ProviderReconciliationWorker? worker = null;
        try
        {
            var logger = new ScanFailureLogger(scanFailure, oracle);
            worker = new ProviderReconciliationWorker(
                scopeFactory,
                TimeProvider.System,
                Options.Create(new ProviderWorkOptions { ScanIntervalSeconds = 60 }),
                logger);
            await worker.StartAsync(CancellationToken.None).ConfigureAwait(true);
            await probeGate.Entered.WaitAsync(deadline.Token).ConfigureAwait(true);
            stopTask = worker.StopAsync(deadline.Token);
            await oracle.RequireAwaitRegisteredAsync("Scan advanced before awaiting scope disposal", deadline.Token).ConfigureAwait(true);
            stopTask.IsCompleted.ShouldBeFalse("Host stop completed while scope disposal was held");

            probeGate.Release();
            await oracle.DisposalFinished.WaitAsync(deadline.Token).ConfigureAwait(true);
            await oracle.ExpectedLog.WaitAsync(deadline.Token).ConfigureAwait(true);
            await stopTask.WaitAsync(deadline.Token).ConfigureAwait(true);

            AssertObserved(worker, scopeFactory, logger);
        }
        catch (Exception exception)
        {
#pragma warning disable S1854 // The value is read by the bounded cleanup below.
            primaryFailure = exception;
#pragma warning restore S1854
            throw;
        }
        finally
        {
            try
            {
                await CleanupAsync(worker, stopTask, root, scopeFactory, oracle, probeGate, primaryFailure).ConfigureAwait(true);
            }
            finally
            {
                worker?.Dispose();
            }
        }
    }

    /// <summary>A faulting scan-scope disposal must be observed by the scan failure boundary, not hang shutdown.</summary>
    /// <returns>The disposal-fault verification task.</returns>
    [Fact]
    public async Task StopCompletesWhenScanScopeDisposalFaults()
    {
        var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var disposalFailure = new InvalidOperationException("scope disposal failed");
            var state = new FaultingDisposalState(disposalFailure);
            var services = new ServiceCollection();
            _ = services.AddScoped(_ => new FaultingDisposalProbe(state));
            _ = services.AddScoped<ReconciliationJobStore>(provider =>
            {
                _ = provider.GetRequiredService<FaultingDisposalProbe>();
                throw new InvalidOperationException("scan failed before SQL");
            });
            await using var root = services.BuildServiceProvider();
            var worker = new ProviderReconciliationWorker(
                root.GetRequiredService<IServiceScopeFactory>(),
                TimeProvider.System,
                Options.Create(new ProviderWorkOptions { ScanIntervalSeconds = 60 }),
                NullLogger<ProviderReconciliationWorker>.Instance);
            try
            {
                await worker.StartAsync(CancellationToken.None).ConfigureAwait(true);
                await state.DisposalStarted.WaitAsync(deadline.Token).ConfigureAwait(true);
                await worker.StopAsync(deadline.Token).ConfigureAwait(true);
                await worker.ExecuteTask.ShouldNotBeNull().WaitAsync(deadline.Token).ConfigureAwait(true);
                worker.ExecuteTask.IsCompletedSuccessfully.ShouldBeTrue("The worker must survive a faulting scope disposal.");
                state.Disposed.ShouldBeTrue("The faulting scope must still dispose.");
            }
            finally
            {
                worker.Dispose();
            }
        }
        finally
        {
            deadline.Dispose();
        }
    }

    private static void AssertObserved(
        ProviderReconciliationWorker worker,
        CountingScopeFactory scopeFactory,
        ScanFailureLogger logger)
    {
        logger.SawExpectedLog.ShouldBeTrue("The failed scan must log the expected event-1 failure.");
        logger.SawDisposalFinished.ShouldBeTrue("The logger must observe real disposal completion before the scan failure is logged.");
        logger.SawGetResultSucceeded.ShouldBeTrue("The logger must observe successful disposal consumption before the scan failure is logged.");
        worker.ExecuteTask.ShouldNotBeNull().IsCompletedSuccessfully.ShouldBeTrue("The worker execution must complete successfully after shutdown.");
        scopeFactory.ScopesCreated.ShouldBe(1, "The failed scan must create exactly one scope.");
        scopeFactory.DisposalsStarted.ShouldBe(1, "The failed scan scope must start exactly one asynchronous disposal.");
        scopeFactory.Consumptions.ShouldBe(1, "The disposal ValueTask must be consumed exactly once.");
        logger.UnexpectedExceptions.ShouldBeEmpty("No unexpected exception may be logged.");
    }

    private static async Task CleanupAsync(
        ProviderReconciliationWorker? worker,
        Task? stopTask,
        ServiceProvider root,
        CountingScopeFactory scopeFactory,
        LifecycleOracle oracle,
        ProbeGate probeGate,
        Exception? primaryFailure)
    {
        probeGate.Release();
        try
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                if (stopTask is null && worker is not null)
                {
                    stopTask = worker.StopAsync(cleanup.Token);
                }

                if (scopeFactory.DisposalsStarted > 0)
                {
                    await oracle.DisposalSettled.WaitAsync(cleanup.Token).ConfigureAwait(false);
                }

                if (stopTask is not null)
                {
                    await stopTask.WaitAsync(cleanup.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                await root.DisposeAsync().AsTask().WaitAsync(cleanup.Token).ConfigureAwait(false);
            }
        }
        catch (Exception cleanupFailure) when (primaryFailure is not null)
        {
            _ = cleanupFailure;
        }
    }

    private sealed class ProbeGate
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable VSTHRD003 // Test-owned continuations; awaited only under the test's bounded deadline.
        internal Task Entered => _entered.Task;

        internal Task WaitForReleaseAsync() => _release.Task;
#pragma warning restore VSTHRD003

        internal void Enter() => _ = _entered.TrySetResult();

        internal void Release() => _ = _release.TrySetResult();
    }

    private sealed class ScopeProbe(ProbeGate gate) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            gate.Enter();
            await gate.WaitForReleaseAsync().ConfigureAwait(false);
        }
    }

    private sealed class LifecycleOracle
    {
        private const string AwaitRegisteredEvent = "AwaitRegistered";
        private const string DisposalFinishedEvent = "DisposalFinished";
        private const string ScanAdvancedEvent = "ScanAdvanced";

        private readonly TaskCompletionSource<string> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _awaitRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposalSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposalFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _expectedLog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _firstResolved;
        private int _realDisposalFinished;
        private int _getResultSucceeded;

#pragma warning disable VSTHRD003 // Test-owned continuations; awaited only under the test's bounded deadline.
        internal Task DisposalSettled => _disposalSettled.Task;

        internal Task DisposalFinished => _disposalFinished.Task;

        internal Task ExpectedLog => _expectedLog.Task;
#pragma warning restore VSTHRD003

        internal bool RealDisposalFinished => Volatile.Read(ref _realDisposalFinished) == 1;

        internal bool GetResultSucceeded => Volatile.Read(ref _getResultSucceeded) == 1;

        internal async Task RequireAwaitRegisteredAsync(string diagnostic, CancellationToken cancellationToken)
        {
            var first = await _first.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            first.ShouldBe(AwaitRegisteredEvent, diagnostic);
        }

        internal void SignalAwaitRegistered()
        {
            _ = _awaitRegistered.TrySetResult();
            ResolveFirst(AwaitRegisteredEvent);
        }

        internal void MarkDisposalSucceeded()
        {
            Volatile.Write(ref _realDisposalFinished, 1);
            _ = _disposalSettled.TrySetResult();
            _ = _disposalFinished.TrySetResult();
            ResolveFirst(DisposalFinishedEvent);
        }

        internal void MarkDisposalFaulted(Exception failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            Volatile.Write(ref _realDisposalFinished, 1);
            _ = _disposalSettled.TrySetResult();
            _ = _disposalFinished.TrySetException(failure);
            ResolveFirst(DisposalFinishedEvent);
        }

        internal void MarkGetResultSucceeded() => Volatile.Write(ref _getResultSucceeded, 1);

        internal void SignalScanAdvanced()
        {
            _ = _expectedLog.TrySetResult();
            ResolveFirst(ScanAdvancedEvent);
        }

        private void ResolveFirst(string eventName)
        {
            if (Interlocked.CompareExchange(ref _firstResolved, 1, 0) == 0)
            {
                _ = _first.TrySetResult(eventName);
            }
        }
    }

    private sealed class CountingScopeFactory(IServiceScopeFactory innerFactory, LifecycleOracle oracle) : IServiceScopeFactory
    {
        private int _scopesCreated;
        private int _disposalsStarted;
        private int _consumptions;

        internal int ScopesCreated => Volatile.Read(ref _scopesCreated);

        internal int DisposalsStarted => Volatile.Read(ref _disposalsStarted);

        internal int Consumptions => Volatile.Read(ref _consumptions);

        public IServiceScope CreateScope()
        {
            _ = Interlocked.Increment(ref _scopesCreated);
            return new ObservedScope(innerFactory.CreateAsyncScope(), this, oracle);
        }

        internal void RecordDisposalStarted() => _ = Interlocked.Increment(ref _disposalsStarted);

        internal void RecordConsumption() => _ = Interlocked.Increment(ref _consumptions);
    }

    private sealed class ObservedScope : IServiceScope, IAsyncDisposable
    {
        private readonly AsyncServiceScope _inner;
        private readonly CountingScopeFactory _factory;
        private readonly LifecycleOracle _oracle;
        private int _disposalStarted;

        internal ObservedScope(AsyncServiceScope inner, CountingScopeFactory factory, LifecycleOracle oracle)
        {
            _inner = inner;
            _factory = factory;
            _oracle = oracle;
        }

        public IServiceProvider ServiceProvider => _inner.ServiceProvider;

        public void Dispose() => _inner.Dispose();

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposalStarted, 1) != 0)
            {
                throw new InvalidOperationException("The observed scope was disposed more than once.");
            }

            _factory.RecordDisposalStarted();
            var source = new DisposalValueTaskSource(_factory, _oracle);
            try
            {
                var innerDisposal = _inner.DisposeAsync();
                _ = CompleteAfterDisposalAsync(innerDisposal, source);
            }
            catch (OperationCanceledException exception)
            {
                source.CompleteWithException(exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                source.CompleteWithException(exception);
            }

            return new ValueTask(source, source.Version);
        }

        private static async Task CompleteAfterDisposalAsync(ValueTask innerDisposal, DisposalValueTaskSource source)
        {
            try
            {
                await innerDisposal.ConfigureAwait(false);
                source.CompleteSuccessfully();
            }
            catch (OperationCanceledException exception)
            {
                source.CompleteWithException(exception);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                source.CompleteWithException(exception);
            }
        }
    }

    private sealed class DisposalValueTaskSource : IValueTaskSource<bool>, IValueTaskSource
    {
        private readonly CountingScopeFactory _factory;
        private readonly LifecycleOracle _oracle;
        private ManualResetValueTaskSourceCore<bool> _core;
        private int _completed;
        private int _consumed;

        internal DisposalValueTaskSource(CountingScopeFactory factory, LifecycleOracle oracle)
        {
            _factory = factory;
            _oracle = oracle;
            _core = new ManualResetValueTaskSourceCore<bool> { RunContinuationsAsynchronously = true };
        }

        internal short Version => _core.Version;

        public void CompleteSuccessfully()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
            {
                return;
            }

            _oracle.MarkDisposalSucceeded();
            _core.SetResult(result: true);
        }

        public void CompleteWithException(Exception exception)
        {
            ArgumentNullException.ThrowIfNull(exception);
            if (Interlocked.Exchange(ref _completed, 1) != 0)
            {
                return;
            }

            _oracle.MarkDisposalFaulted(exception);
            _core.SetException(exception);
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) => OnCompletedCore(continuation, state, token, flags);

        void IValueTaskSource.GetResult(short token) => _ = Consume(token);

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _core.GetStatus(token);

        void IValueTaskSource<bool>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags) => OnCompletedCore(continuation, state, token, flags);

        bool IValueTaskSource<bool>.GetResult(short token) => Consume(token);

        private void OnCompletedCore(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            _core.OnCompleted(continuation, state, token, flags);
            _oracle.SignalAwaitRegistered();
        }

        private bool Consume(short token)
        {
            var result = _core.GetResult(token);
            if (Interlocked.Exchange(ref _consumed, 1) != 0)
            {
                throw new InvalidOperationException("The disposal ValueTask was consumed more than once.");
            }

            _factory.RecordConsumption();
            _oracle.MarkGetResultSucceeded();
            return result;
        }
    }

    private sealed class ScanFailureLogger : ILogger<ProviderReconciliationWorker>
    {
        private readonly InvalidOperationException _scanFailure;
        private readonly LifecycleOracle _oracle;
        private readonly Lock _unexpectedGate = new();
        private readonly List<Exception> _unexpectedExceptions = [];
        private int _sawExpectedLog;
        private int _sawDisposalFinished;
        private int _sawGetResultSucceeded;

        internal ScanFailureLogger(InvalidOperationException scanFailure, LifecycleOracle oracle)
        {
            _scanFailure = scanFailure;
            _oracle = oracle;
        }

        internal bool SawExpectedLog => Volatile.Read(ref _sawExpectedLog) == 1;

        internal bool SawDisposalFinished => Volatile.Read(ref _sawDisposalFinished) == 1;

        internal bool SawGetResultSucceeded => Volatile.Read(ref _sawGetResultSucceeded) == 1;

        internal IReadOnlyList<Exception> UnexpectedExceptions
        {
            get
            {
                lock (_unexpectedGate)
                {
                    return [.. _unexpectedExceptions];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            _ = formatter(state, exception);
            if (eventId.Id == 1 && ReferenceEquals(exception, _scanFailure))
            {
                Volatile.Write(ref _sawDisposalFinished, _oracle.RealDisposalFinished ? 1 : 0);
                Volatile.Write(ref _sawGetResultSucceeded, _oracle.GetResultSucceeded ? 1 : 0);
                Volatile.Write(ref _sawExpectedLog, 1);
                _oracle.SignalScanAdvanced();
                return;
            }

            if (exception is not null)
            {
                lock (_unexpectedGate)
                {
                    _unexpectedExceptions.Add(exception);
                }
            }
        }
    }

    private sealed class FaultingDisposalState(InvalidOperationException failure)
    {
        private readonly TaskCompletionSource _disposalStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable VSTHRD003 // Test-owned continuation; awaited only under the test's bounded deadline.
        internal Task DisposalStarted => _disposalStarted.Task;
#pragma warning restore VSTHRD003

        internal InvalidOperationException Failure => failure;

        internal bool Disposed { get; set; }

        internal void MarkDisposalStarted()
        {
            Disposed = true;
            _ = _disposalStarted.TrySetResult();
        }
    }

    private sealed class FaultingDisposalProbe(FaultingDisposalState state) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            state.MarkDisposalStarted();
            return ValueTask.FromException(state.Failure);
        }
    }
}
