using System.Data.Common;
using Grpc.Core;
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

namespace Licensing.IntegrationTests;

/// <summary>Attributes Licensing directory and EF work to one explicitly observed wire request.</summary>
internal sealed class LicensingAccessObserver
{
    private const string MeasurementHeader = "x-test-licensing-measurement";
    private readonly AsyncLocal<Measurement?> _current = new();
    private Measurement? _armed;

    internal Measurement Arm(Metadata headers)
    {
        var measurement = new Measurement(Guid.NewGuid().ToString("N"));
        Volatile.Write(ref _armed, measurement);
        headers.Add(MeasurementHeader, measurement.Id);
        return measurement;
    }

    internal void Attach(IServiceCollection services)
    {
        _ = services.AddSingleton<IStartupFilter>(new Boundary(this));
        _ = services.RemoveAll<ITenantDirectory>();
        _ = services.AddScoped<ITenantDirectory>(provider => new Directory(provider.GetRequiredService<KeycloakTenantStore>(), this));
        _ = services.AddSingleton<IDbContextOptionsConfiguration<LicensingReadDbContext>>(new ObserverOptions<LicensingReadDbContext>(this));
        _ = services.AddSingleton<IDbContextOptionsConfiguration<LicensingWriteDbContext>>(new ObserverOptions<LicensingWriteDbContext>(this));
    }

    private void Database(bool mutation)
    {
        if (_current.Value is { } current)
        {
            current.Commands++;
            if (mutation)
            {
                current.Mutations++;
            }
        }
    }

    internal sealed class Measurement(string id)
    {
        internal string Id { get; } = id;

        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal int Ingress { get; set; }

        internal int Directory { get; set; }

        internal int Commands { get; set; }

        internal int Mutations { get; set; }
    }

    private sealed class Boundary(LicensingAccessObserver observer) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => builder =>
        {
            _ = builder.Use(async (context, nextMiddleware) =>
            {
                var measurement = Volatile.Read(ref observer._armed);
                if (measurement is null || !string.Equals(context.Request.Headers[MeasurementHeader], measurement.Id, StringComparison.Ordinal))
                {
                    await nextMiddleware(context).ConfigureAwait(false);
                    return;
                }

                observer._current.Value = measurement;
                measurement.Ingress++;
                try
                {
                    await nextMiddleware(context).ConfigureAwait(false);
                }
                finally
                {
                    observer._current.Value = null;
                    _ = measurement.Completion.TrySetResult();
                }
            });
            next(builder);
        };
    }

    private sealed class Directory(ITenantDirectory inner, LicensingAccessObserver observer) : ITenantDirectory
    {
        public Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
        {
            if (observer._current.Value is { } current)
            {
                current.Directory++;
            }

            return inner.IsActiveAsync(tenantId, cancellationToken);
        }
    }

    private sealed class Commands(LicensingAccessObserver observer) : DbCommandInterceptor
    {
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
            => Record(eventData, result);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Record(eventData, result));

        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
            => Record(eventData, result);

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Record(eventData, result));

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
            => Record(eventData, result, mutation: true);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Record(eventData, result, mutation: true));

        private T Record<T>(CommandEventData eventData, T result, bool mutation = false)
        {
            observer.Database(mutation || eventData.CommandSource == CommandSource.SaveChanges);
            return result;
        }
    }

    private sealed class Saves(LicensingAccessObserver observer) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            observer.Database(mutation: true);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            observer.Database(mutation: true);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ObserverOptions<TContext>(LicensingAccessObserver observer) : IDbContextOptionsConfiguration<TContext>
        where TContext : DbContext
    {
        void IDbContextOptionsConfiguration<TContext>.Configure(IServiceProvider serviceProvider, DbContextOptionsBuilder optionsBuilder) =>
            _ = optionsBuilder.AddInterceptors(new Commands(observer), new Saves(observer));
    }
}
