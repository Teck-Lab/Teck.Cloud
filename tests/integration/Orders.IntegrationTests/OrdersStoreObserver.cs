using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Text.Json.Nodes;
using ErrorOr;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.MultiTenancy;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Application.Orders.Ports;
using Teck.Cloud.Commerce.Orders.Infrastructure.Database;
using Teck.Cloud.Commerce.Orders.Infrastructure.Security;

namespace Orders.IntegrationTests;

/// <summary>Observes EF commands and tenant resolution in one real Orders host.</summary>
/// <remarks>Explicit request scopes survive Wolverine activity changes without attributing unrelated worker commands.</remarks>
internal sealed class OrdersStoreObserver
{
    /// <summary>The PostgreSQL table read by the authoritative Orders entitlement check.</summary>
    internal const string OrdersTable = "orders.\"Orders\"";

    internal const string RequestHeader = "x-test-request-scope";
    internal const string RequestBodyLimitHeader = "x-test-max-request-body-size";

    private readonly ConcurrentDictionary<string, RequestWork> _pending = new(StringComparer.Ordinal);
    private readonly AsyncLocal<RequestWork?> _current = new();
    private readonly ConcurrentQueue<StoreRead> _reads = new();
    private readonly ConcurrentQueue<GrantQuery> _grants = new();
    private long _sequence;
    private long _httpDirectoryCalls;

    internal bool FailGrantReads { get; set; }

    internal Func<string, bool>? OrganizationDirectoryFailure { get; set; }

    /// <summary>Gets the latest recorded sequence; capture it to open an observation window.</summary>
    internal long Sequence => Interlocked.Read(ref _sequence);

    internal long DirectoryCalls => Interlocked.Read(ref _httpDirectoryCalls);

    internal void Attach(IServiceCollection services)
    {
        Attach<OrdersWriteDbContext>(services, this);
        Attach<OrdersReadDbContext>(services, this);
        _ = services.AddSingleton<IStartupFilter>(new RequestFilter(this));
        _ = services.AddHttpContextAccessor();
        _ = services.RemoveAll<ITenantDirectory>();
        _ = services.AddScoped<ITenantDirectory>(provider => new DirectoryObserver(
            provider.GetRequiredService<KeycloakTenantStore>(), provider.GetRequiredService<IHttpContextAccessor>(), this));
        _ = services.RemoveAll<IStaffOrganizationDirectory>();
        _ = services.AddScoped<IStaffOrganizationDirectory>(provider => new OrganizationDirectoryObserver(
            new KeycloakStaffOrganizationDirectory(
                provider.GetRequiredService<ITenantDirectory>(),
                provider.GetRequiredService<KeycloakTenantStore>()),
            provider.GetRequiredService<IHttpContextAccessor>(),
            this));
        _ = services.RemoveAll<IStaffGrantReader>();
        _ = services.AddScoped<IStaffGrantReader>(provider => new GrantObserver(
            new StaffGrantReader(provider.GetRequiredService<NpgsqlDataSource>()), this));
    }

    internal Task<(ApiResponse Response, RequestWork Work)> ObserveHttpAsync(
        CommerceHttp http,
        HttpBearer token,
        string path,
        JsonObject? body,
        CancellationToken cancellationToken) => ObserveAsync(
            scope => http.SendAsync(
                body is null ? HttpMethod.Get : HttpMethod.Post,
                path,
                token,
                body,
                cancellationToken,
                new Dictionary<string, string>(StringComparer.Ordinal) { [RequestHeader] = scope }),
            cancellationToken);

    internal async Task<(T Response, RequestWork Work)> ObserveAsync<T>(Func<string, Task<T>> send, CancellationToken cancellationToken)
    {
        var scope = Guid.NewGuid().ToString("N");
        var work = new RequestWork();
        _pending[scope] = work;
        try
        {
            var response = await send(scope).ConfigureAwait(false);
            await work.Completed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return (response, work);
        }
        finally
        {
            _ = _pending.TryRemove(scope, out _);
        }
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

    /// <summary>Returns the primary grant reads recorded after a window opened.</summary>
    /// <param name="afterSequence">The sequence captured immediately before the request.</param>
    /// <returns>The recorded grant queries in start order.</returns>
    internal IReadOnlyList<GrantQuery> GrantsAfter(long afterSequence) =>
        [.. _grants.Where(grant => grant.StartSequence > afterSequence).OrderBy(static grant => grant.StartSequence)];

    private static void Attach<TContext>(IServiceCollection services, OrdersStoreObserver observer)
        where TContext : DbContext =>
        services.AddSingleton<IDbContextOptionsConfiguration<TContext>>(
            new StoreReadDbContextOptions<TContext>(observer));

    private void Record(DbCommand command, CommandEventData eventData, string kind)
    {
        var values = new string[command.Parameters.Count];
        for (var index = 0; index < command.Parameters.Count; index++)
        {
            values[index] = Convert.ToString(command.Parameters[index].Value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        var connection = (NpgsqlConnection)command.Connection!;
        var entry = new StoreRead(
            Interlocked.Increment(ref _sequence),
            DateTimeOffset.UtcNow,
            kind,
            command.CommandText,
            values,
            eventData.Context is OrdersReadDbContext,
            connection.Port,
            connection.UserName);
        _reads.Enqueue(entry);
        _current.Value?.Commands.Enqueue(entry);
    }

    private void RecordDirectory()
    {
        var sequence = Interlocked.Increment(ref _sequence);
        _ = Interlocked.Increment(ref _httpDirectoryCalls);
        _current.Value?.RecordDirectory(sequence);
    }

    private void RecordGrant(GrantQuery grant)
    {
        _grants.Enqueue(grant);
        _current.Value?.Grants.Enqueue(grant);
    }

    internal sealed class RequestWork
    {
        private int _directoryCalls;

        internal ConcurrentQueue<StoreRead> Commands { get; } = new();

        internal ConcurrentQueue<GrantQuery> Grants { get; } = new();

        internal ConcurrentQueue<long> DirectorySequences { get; } = new();

        internal int DirectoryCalls => Volatile.Read(ref _directoryCalls);

        internal TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void RecordDirectory(long sequence)
        {
            _ = Interlocked.Increment(ref _directoryCalls);
            DirectorySequences.Enqueue(sequence);
        }
    }

    private sealed class RequestFilter(OrdersStoreObserver observer) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            _ = app.Use(async (http, invoke) =>
            {
                if (http.Request.Headers.TryGetValue(RequestBodyLimitHeader, out var limit)
                    && long.TryParse(limit.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
                    && http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
                {
                    feature.MaxRequestBodySize = bytes;
                }

                if (!http.Request.Headers.TryGetValue(RequestHeader, out var scope)
                    || !observer._pending.TryRemove(scope.ToString(), out var work))
                {
                    await invoke(http).ConfigureAwait(false);
                    return;
                }

                observer._current.Value = work;
                try
                {
                    await invoke(http).ConfigureAwait(false);
                }
                finally
                {
                    observer._current.Value = null;
                    work.Completed.SetResult();
                }
            });
            next(app);
        };
    }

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

    private sealed class OrganizationDirectoryObserver(
        IStaffOrganizationDirectory inner,
        IHttpContextAccessor http,
        OrdersStoreObserver observer) : IStaffOrganizationDirectory
    {
        public Task<ErrorOr<StaffOrganization?>> FindAsync(string tenantId, CancellationToken cancellationToken)
        {
            if (http.HttpContext is not null)
            {
                observer.RecordDirectory();
            }

            return observer.OrganizationDirectoryFailure?.Invoke(tenantId) == true
                ? Task.FromResult<ErrorOr<StaffOrganization?>>(Error.Failure(
                    CommerceErrorCodes.DependencyUnavailable,
                    "Injected organization directory failure."))
                : inner.FindAsync(tenantId, cancellationToken);
        }
    }

    private sealed class GrantObserver(IStaffGrantReader inner, OrdersStoreObserver observer) : IStaffGrantReader
    {
        public async Task<ErrorOr<IReadOnlyList<string>>> GetTenantIdsAsync(
            string issuer,
            string subject,
            string permission,
            CancellationToken cancellationToken)
        {
            var start = Interlocked.Increment(ref observer._sequence);
            var call = new GrantQuery(start, issuer, subject, permission);
            if (observer.FailGrantReads)
            {
                observer.RecordGrant(call with { Failed = true });
                return Error.Failure(CommerceErrorCodes.DependencyUnavailable, "Injected staff grant failure.");
            }

            try
            {
                var result = await inner.GetTenantIdsAsync(issuer, subject, permission, cancellationToken).ConfigureAwait(false);
                observer.RecordGrant(call with { Failed = result.IsError, TenantCount = result.IsSuccess ? result.Value.Count : 0 });
                return result;
            }
            catch
            {
                observer.RecordGrant(call with { Failed = true });
                throw;
            }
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
            observer.Record(command, eventData, "reader");
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            observer.Record(command, eventData, "reader");
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            observer.Record(command, eventData, "nonquery");
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            observer.Record(command, eventData, "nonquery");
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result)
        {
            observer.Record(command, eventData, "scalar");
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            observer.Record(command, eventData, "scalar");
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>One recorded primary staff-grant read, ordered by its start sequence.</summary>
    /// <param name="StartSequence">The stable process-local sequence captured before the query began.</param>
    /// <param name="Issuer">The trusted admin issuer bound in the query.</param>
    /// <param name="Subject">The authenticated staff subject bound in the query.</param>
    /// <param name="Permission">The required operation permission bound in the query.</param>
    /// <param name="Failed">Whether the query failed closed.</param>
    /// <param name="TenantCount">The number of assigned organizations returned.</param>
    internal sealed record GrantQuery(
        long StartSequence,
        string Issuer,
        string Subject,
        string Permission,
        bool Failed = false,
        int TenantCount = 0);

    /// <summary>One recorded relational command.</summary>
    /// <param name="Sequence">The stable process-local recording order.</param>
    /// <param name="StartedUtc">The observation instant.</param>
    /// <param name="Kind">The EF Core execution kind.</param>
    /// <param name="CommandText">The exact SQL text.</param>
    /// <param name="ParameterValues">The invariant string form of every command parameter.</param>
    /// <param name="ReadContext">Whether the service's read context issued the command.</param>
    /// <param name="Port">The actual PostgreSQL endpoint port.</param>
    /// <param name="User">The login used by the command.</param>
    internal sealed record StoreRead(
        long Sequence,
        DateTimeOffset StartedUtc,
        string Kind,
        string CommandText,
        IReadOnlyList<string> ParameterValues,
        bool ReadContext,
        int Port,
        string? User)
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
