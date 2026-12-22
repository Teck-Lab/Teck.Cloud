using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;

namespace Orders.IntegrationTests;

/// <summary>Test-only observation of real EF Core relational reads executed inside one commerce host.</summary>
/// <remarks>
/// The observer is installed through the host's test composition hook and records every relational
/// <see cref="DbCommand"/> before it executes. Wolverine can dispatch a handler on its own activity
/// trace, so request assertion uses an explicit sequence window opened immediately before the awaited
/// HTTP/gRPC call and correlates commands by the scenario's unique order identifier. A concurrent
/// background worker reading the same order inside that window would be indistinguishable, which is
/// why the scenarios use settled orders and assert positive controls before each denial.
/// </remarks>
internal sealed class OrdersStoreObserver
{
    /// <summary>The PostgreSQL table read by the authoritative Orders entitlement check.</summary>
    internal const string OrdersTable = "orders.\"Orders\"";

    private readonly ConcurrentQueue<StoreRead> _reads = new();
    private long _sequence;
    private long _httpDirectoryCalls;

    /// <summary>Gets the latest recorded sequence; capture it to open an observation window.</summary>
    internal long Sequence => Interlocked.Read(ref _sequence);

    internal long DirectoryCalls => Interlocked.Read(ref _httpDirectoryCalls);

    internal void Attach(IServiceCollection services)
    {
        Attach<OrdersWriteDbContext>(services, this);
        Attach<OrdersReadDbContext>(services, this);
        _ = services.AddHttpContextAccessor();
        _ = services.RemoveAll<ITenantDirectory>();
        _ = services.AddScoped<ITenantDirectory>(provider => new DirectoryObserver(
            provider.GetRequiredService<KeycloakTenantStore>(), provider.GetRequiredService<IHttpContextAccessor>(), this));
    }

    /// <summary>Returns the read commands recorded after a window opened.</summary>
    /// <param name="afterSequence">The sequence captured immediately before the request.</param>
    /// <param name="orderId">The unique binding identifier that must appear in a parameter value.</param>
    /// <param name="table">The exact table fragment the read must target, or null for any table.</param>
    /// <returns>The correlated read commands in recording order.</returns>
    internal IReadOnlyList<StoreRead> CorrelatedReads(long afterSequence, Guid orderId, string? table = null) =>
        [.. _reads.Where(read => read.Sequence > afterSequence && read.IsRead && read.ContainsParameter(orderId) && (table is null || read.CommandText.Contains(table, StringComparison.OrdinalIgnoreCase))).OrderBy(static read => read.Sequence)];

    /// <summary>Returns all commands recorded after a window opened, including reads without an order predicate.</summary>
    /// <param name="afterSequence">The sequence captured immediately before the request.</param>
    /// <param name="table">The exact table fragment the command must target, or null for any table.</param>
    /// <returns>The commands in recording order.</returns>
    internal IReadOnlyList<StoreRead> ReadsAfter(long afterSequence, string? table = null) =>
        [.. _reads.Where(read => read.Sequence > afterSequence && (table is null || read.CommandText.Contains(table, StringComparison.OrdinalIgnoreCase))).OrderBy(static read => read.Sequence)];

    private static void Attach<TContext>(IServiceCollection services, OrdersStoreObserver observer)
        where TContext : DbContext =>
        services.AddSingleton<IDbContextOptionsConfiguration<TContext>>(
            new StoreReadDbContextOptions<TContext>(observer));

    private void Record(DbCommand command, string kind)
    {
        var values = new string[command.Parameters.Count];
        for (var index = 0; index < command.Parameters.Count; index++)
        {
            values[index] = Convert.ToString(command.Parameters[index].Value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        _reads.Enqueue(new StoreRead(
            Interlocked.Increment(ref _sequence),
            DateTimeOffset.UtcNow,
            kind,
            command.CommandText,
            values));
    }

    private void RecordDirectory() => Interlocked.Increment(ref _httpDirectoryCalls);

    private sealed class DirectoryObserver(ITenantDirectory inner, IHttpContextAccessor http, OrdersStoreObserver observer) : ITenantDirectory
    {
        public Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
        {
            if (http.HttpContext is not null)
            {
                observer.RecordDirectory();
            }

            return inner.IsActiveAsync(tenantId, cancellationToken);
        }
    }

    private sealed class StoreReadDbContextOptions<TContext>(OrdersStoreObserver observer)
        : IDbContextOptionsConfiguration<TContext>
        where TContext : DbContext
    {
        void IDbContextOptionsConfiguration<TContext>.Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder)
        {
            _ = serviceProvider;
            _ = optionsBuilder.AddInterceptors(new StoreReadCommandInterceptor(observer));
        }
    }

    private sealed class StoreReadCommandInterceptor(OrdersStoreObserver observer) : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            _ = eventData;
            observer.Record(command, "reader");
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            _ = eventData;
            _ = cancellationToken;
            observer.Record(command, "reader");
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result)
        {
            _ = eventData;
            observer.Record(command, "scalar");
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            _ = eventData;
            _ = cancellationToken;
            observer.Record(command, "scalar");
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>One recorded relational command.</summary>
    /// <param name="Sequence">The stable process-local recording order.</param>
    /// <param name="StartedUtc">The observation instant.</param>
    /// <param name="Kind">The EF Core execution kind.</param>
    /// <param name="CommandText">The exact SQL text.</param>
    /// <param name="ParameterValues">The invariant string form of every command parameter.</param>
    internal sealed record StoreRead(
        long Sequence,
        DateTimeOffset StartedUtc,
        string Kind,
        string CommandText,
        IReadOnlyList<string> ParameterValues)
    {
        /// <summary>Gets a value indicating whether the command is a relational read.</summary>
        internal bool IsRead => CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);

        /// <summary>Returns whether any parameter carries the exact identifier.</summary>
        /// <param name="value">The identifier to find.</param>
        /// <returns>True for an exact invariant UUID match.</returns>
        internal bool ContainsParameter(Guid value)
        {
            var formatted = value.ToString("D");
            return ParameterValues.Any(candidate => string.Equals(candidate, formatted, StringComparison.OrdinalIgnoreCase));
        }
    }
}
