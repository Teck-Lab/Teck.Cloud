#pragma warning disable IDE0021, IDE0032, IDE0046, IDE0058, MA0051, RCS1085, RCS1141, SA1201, SA1202, SA1204, SA1214, SA1600, SA1642, VSTHRD202, IDE0350
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Licensing.Infrastructure.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>
/// Test-only request-attributed witness for private RPC authorization ordering.
/// </summary>
/// <remarks>
/// One singleton is shared by the Orders and Licensing hosts. It is dormant until a
/// single W3C trace id is armed. Only that trace contributes counts, so arrange/seed,
/// migrations, background workers and fixture verification cannot inflate a proof.
/// </remarks>
internal sealed class PrivateRpcDataAccessWitness : IDisposable
{
    private readonly ConcurrentDictionary<string, RequestRecord> _requests = new(StringComparer.Ordinal);
    private readonly ActivityListener _listener;

    /// <summary>Initializes the witness and its real gRPC client activity listener.</summary>
    internal PrivateRpcDataAccessWitness()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, "Microsoft.AspNetCore", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = static _ => { },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>Arms exactly one trace and returns its measurement.</summary>
    /// <param name="traceId">A 32-character lowercase W3C trace id.</param>
    /// <param name="path">The exact measured RPC path; downstream calls with the same trace do not count as ingress.</param>
    /// <returns>The request measurement.</returns>
    /// <exception cref="ArgumentException">The trace id is not canonical.</exception>
    /// <exception cref="InvalidOperationException">The trace is already armed.</exception>
    internal RequestMeasurement Arm(string traceId, string path)
    {
        if (!Guid.TryParseExact(traceId, "N", out _))
        {
            throw new ArgumentException("A canonical 32-hex trace id is required.", nameof(traceId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var record = new RequestRecord(path);
        if (!_requests.TryAdd(traceId, record))
        {
            throw new InvalidOperationException("The trace is already armed.");
        }

        return new RequestMeasurement(this, traceId, record);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _listener.Dispose();
        _requests.Clear();
    }

    /// <summary>Installs the request ingress/completion filter and directory/EF observers.</summary>
    /// <param name="services">The host service collection.</param>
    /// <param name="witness">The shared witness.</param>
    internal static void Attach(IServiceCollection services, PrivateRpcDataAccessWitness witness)
    {
        _ = services.AddSingleton(witness);
        _ = services.AddSingleton<IStartupFilter>(new RequestBoundaryStartupFilter(witness));
        _ = services.RemoveAll<ITenantDirectory>();
        _ = services.AddScoped<ITenantDirectory>(provider =>
            new CountingTenantDirectory(provider.GetRequiredService<KeycloakTenantStore>(), witness));
        Attach<OrdersReadDbContext>(services, witness);
        Attach<OrdersWriteDbContext>(services, witness);
        Attach<LicensingReadDbContext>(services, witness);
        Attach<LicensingWriteDbContext>(services, witness);
    }

    private static void Attach<TContext>(IServiceCollection services, PrivateRpcDataAccessWitness witness)
        where TContext : DbContext =>
        services.AddSingleton<IDbContextOptionsConfiguration<TContext>>(
            new WitnessDbContextOptions<TContext>(witness));

    private void Ingress(string? traceId, string path)
    {
        var record = FindRecord(traceId);
        if (record is null)
        {
            return;
        }

        if (record.IsLicensing && path.Contains("Orders", StringComparison.Ordinal))
        {
            record.IncrementDownCall();
        }

        if (record.Matches(path))
        {
            record.IncrementIngress();
        }
    }

    private void Complete(string? traceId, string path)
    {
        if (FindRecord(traceId) is { } record && record.Matches(path))
        {
            record.IncrementCompletion();
        }
    }

    private RequestRecord? FindRecord(string? traceId)
    {
        if (traceId is not null && _requests.TryGetValue(traceId, out var exact))
        {
            return exact;
        }

        return _requests.Count == 1 ? _requests.Values.Single() : null;
    }

    private void RecordDatabase(string? traceId, bool mutation)
    {
        if (FindRecord(traceId) is { } record)
        {
            record.IncrementDatabase();
            if (mutation)
            {
                record.IncrementMutation();
            }
        }
    }

    private void RecordDirectory(string? traceId)
    {
        if (FindRecord(traceId) is { } record)
        {
            record.IncrementDirectory();
        }
    }

    private static string? CurrentTraceId() => Activity.Current?.TraceId.ToString();

    /// <summary>One armed request measurement.</summary>
    internal sealed class RequestMeasurement : IDisposable
    {
        private readonly PrivateRpcDataAccessWitness _witness;
        private readonly RequestRecord _record;
        private readonly string _traceId;
        private int _disposed;

        internal RequestMeasurement(PrivateRpcDataAccessWitness witness, string traceId, RequestRecord record)
        {
            _witness = witness;
            _traceId = traceId;
            _record = record;
        }

        /// <summary>Waits for the inbound request to complete.</summary>
        /// <param name="cancellationToken">Operation cancellation.</param>
        /// <returns>The request counts.</returns>
        internal async Task<RequestCounts> WaitAsync(CancellationToken cancellationToken)
        {
            await _record.Completion.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            return new RequestCounts(
                _record.Ingress,
                _record.CompletionCount,
                _record.Directory,
                _record.Database,
                _record.Mutation,
                _record.DownCalls);
        }

        /// <summary>Gets the trace id.</summary>
        internal string TraceId => _traceId;

        /// <summary>Waits briefly for a Licensing-to-Orders down-call observed on the downstream host.</summary>
        /// <param name="cancellationToken">Operation cancellation.</param>
        /// <returns>The wait task.</returns>
        internal Task WaitForDownCallAsync(CancellationToken cancellationToken) =>
            _record.DownCallSeen.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _ = _witness._requests.TryRemove(_traceId, out _);
            }
        }
    }

    /// <summary>Per-request boundary counts.</summary>
    internal sealed record RequestCounts(
        int Ingress,
        int Completion,
        int Directory,
        int Database,
        int Mutation,
        int DownCall);

    internal sealed class RequestRecord
    {
        private int _ingress;
        private int _completion;
        private int _directory;
        private int _database;
        private int _mutation;
        private int _downCalls;

        private readonly string _expectedPath;

        internal RequestRecord(string expectedPath) => _expectedPath = expectedPath;

        internal bool Matches(string path) => string.Equals(_expectedPath, path, StringComparison.Ordinal);

        internal bool IsLicensing => _expectedPath.Contains("Licensing", StringComparison.Ordinal);

        internal TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<bool> DownCallSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Ingress => Volatile.Read(ref _ingress);

        internal int CompletionCount => Volatile.Read(ref _completion);

        internal int Directory => Volatile.Read(ref _directory);

        internal int Database => Volatile.Read(ref _database);

        internal int Mutation => Volatile.Read(ref _mutation);

        internal int DownCalls => Volatile.Read(ref _downCalls);

        internal void IncrementIngress() => Interlocked.Increment(ref _ingress);

        internal void IncrementCompletion()
        {
            _ = Interlocked.Increment(ref _completion);
            _ = Completion.TrySetResult(true);
        }

        internal void IncrementDirectory() => Interlocked.Increment(ref _directory);

        internal void IncrementDatabase() => Interlocked.Increment(ref _database);

        internal void IncrementMutation() => Interlocked.Increment(ref _mutation);

        internal void IncrementDownCall()
        {
            _ = Interlocked.Increment(ref _downCalls);
            _ = DownCallSeen.TrySetResult(true);
        }
    }

    private sealed class RequestBoundaryStartupFilter(PrivateRpcDataAccessWitness witness) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => application =>
        {
            application.Use(async (context, nextMiddleware) =>
            {
                var traceId = CurrentTraceId();
                var path = context.Request.Path.Value ?? string.Empty;
                witness.Ingress(traceId, path);
                try
                {
                    await nextMiddleware().ConfigureAwait(false);
                }
                finally
                {
                    witness.Complete(traceId, path);
                }
            });
            next(application);
        };
    }

    private sealed class CountingTenantDirectory(ITenantDirectory inner, PrivateRpcDataAccessWitness witness) : ITenantDirectory
    {
        public async Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
        {
            witness.RecordDirectory(CurrentTraceId());
            return await inner.IsActiveAsync(tenantId, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CountingCommandInterceptor(PrivateRpcDataAccessWitness witness) : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            _ = command;
            _ = eventData;
            witness.RecordDatabase(CurrentTraceId(), mutation: false);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            _ = command;
            _ = eventData;
            _ = cancellationToken;
            witness.RecordDatabase(CurrentTraceId(), mutation: false);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            _ = command;
            _ = eventData;
            witness.RecordDatabase(CurrentTraceId(), mutation: false);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            _ = command;
            _ = eventData;
            _ = cancellationToken;
            witness.RecordDatabase(CurrentTraceId(), mutation: false);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            _ = command;
            _ = eventData;
            witness.RecordDatabase(CurrentTraceId(), mutation: true);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _ = command;
            _ = eventData;
            _ = cancellationToken;
            witness.RecordDatabase(CurrentTraceId(), mutation: true);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class CountingSaveChangesInterceptor(PrivateRpcDataAccessWitness witness) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            _ = eventData;
            witness.RecordDatabase(CurrentTraceId(), mutation: true);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            _ = eventData;
            _ = cancellationToken;
            witness.RecordDatabase(CurrentTraceId(), mutation: true);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class WitnessDbContextOptions<TContext>(PrivateRpcDataAccessWitness witness)
        : IDbContextOptionsConfiguration<TContext>
        where TContext : DbContext
    {
        void IDbContextOptionsConfiguration<TContext>.Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder)
        {
            _ = serviceProvider;
            _ = optionsBuilder.AddInterceptors(
                new CountingCommandInterceptor(witness),
                new CountingSaveChangesInterceptor(witness));
        }
    }
}
