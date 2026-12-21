using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SharedKernel.Core.MultiTenancy;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>One real commerce process composed through its production Build API.</summary>
internal sealed class CommerceHost : IAsyncDisposable
{
    private readonly Func<string[], WebApplication> _build;
    private Uri? _expectedHttpAddress;
    private OwnedLoopbackListener? _auxiliaryGrpc;
    private OwnedLoopbackListener? _auxiliaryHttp;
    private string[] _args;
    private WebApplication? _application;

    private CommerceHost(
        Func<string[], WebApplication> build,
        string[] args,
        Uri? httpAddress,
        Uri? grpcAddress)
    {
        _build = build;
        _args = args;
        _expectedHttpAddress = httpAddress;
        GrpcAddress = grpcAddress;
    }

    private CommerceHost(Func<string[], OwnedLoopbackListener, OwnedLoopbackListener, WebApplication> build)
    {
        _args = [];
        _build = args => build(args, _auxiliaryGrpc!, _auxiliaryHttp!);
    }

    internal Uri? HttpAddress { get; private set; }

    internal Uri? GrpcAddress { get; private set; }

    internal bool IsRunning => _application is not null;

    internal WebApplication Application => _application ?? throw new InvalidOperationException("The host is not running.");

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        Exception? stopFailure = null;
        try
        {
            await StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            stopFailure = failure;
            throw;
        }
        finally
        {
            if (stopFailure is null)
            {
                await CommerceFixtureCleanup.DisposeAsync(_auxiliaryHttp, _auxiliaryGrpc).ConfigureAwait(false);
            }
            else
            {
                await CommerceFixtureCleanup.AfterFailureAsync(stopFailure, _auxiliaryHttp, _auxiliaryGrpc).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<CommerceHost> StartAsync(
        Func<string[], WebApplication> build,
        string[] args,
        Uri? httpAddress,
        Uri? grpcAddress,
        CancellationToken cancellationToken)
    {
        var host = new CommerceHost(build, args, httpAddress, grpcAddress);
        await host.StartAsync(cancellationToken).ConfigureAwait(false);
        return host;
    }

    internal static async Task<CommerceHost> StartAuxiliaryOrdersAsync(
        Func<string[], OwnedLoopbackListener, OwnedLoopbackListener, WebApplication> build,
        Func<Uri, Uri, string[]> arguments,
        CancellationToken cancellationToken)
    {
        var host = new CommerceHost(build);
        try
        {
            host._auxiliaryGrpc = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
            host._auxiliaryHttp = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
            host.GrpcAddress = host._auxiliaryGrpc.Address;
            host._expectedHttpAddress = host._auxiliaryHttp.Address;
            host._args = arguments(host.GrpcAddress, host._expectedHttpAddress);
            await host.StartAsync(cancellationToken).ConfigureAwait(false);
            return host;
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, host).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_application is not null)
        {
            throw new InvalidOperationException("The host is already running.");
        }

        var application = _build(_args);
        try
        {
            await MigrateAsync(application, cancellationToken).ConfigureAwait(false);
            await application.StartAsync(cancellationToken).ConfigureAwait(false);
            if (_expectedHttpAddress is null && GrpcAddress is null)
            {
                HttpAddress = BoundLoopback.Read(application, Uri.UriSchemeHttps);
            }
            else
            {
                EnsureListened(application, _expectedHttpAddress, GrpcAddress);
                HttpAddress = _expectedHttpAddress;
            }

            _application = application;
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, application).ConfigureAwait(false);
            throw;
        }
    }

    internal Task StopAsync(CancellationToken cancellationToken)
    {
        if (_application is null)
        {
            return Task.CompletedTask;
        }

        var application = _application;
        _application = null;
        return CommerceFixtureCleanup.StopAndDisposeAsync(application, cancellationToken);
    }

    /// <summary>Restarts the process composition against the same durable dependencies.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    internal async Task RestartAsync(CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restarts with a changed configuration, preserving the same listeners.</summary>
    /// <param name="args">The new production settings.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    internal async Task RestartAsync(string[] args, CancellationToken cancellationToken)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        _args = args;
        await StartAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task MigrateAsync(WebApplication application, CancellationToken cancellationToken)
    {
        foreach (var name in new[] { "Orders.Infrastructure", "Licensing.Infrastructure" })
        {
            try
            {
                _ = Assembly.Load(name);
            }
            catch (FileNotFoundException)
            {
                // The host has not composed this service assembly in the current lane.
            }
        }

        var contexts = AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly =>
            {
                try
                {
                    return assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException)
                {
                    return [];
                }
            })
            .Where(type => !type.IsAbstract
                && typeof(DbContext).IsAssignableFrom(type)
                && type.Name.EndsWith("WriteDbContext", StringComparison.Ordinal))
            .Distinct()
            .ToArray();
        foreach (var type in contexts)
        {
            var scope = application.Services.CreateAsyncScope();
            await using var configuredScope = scope.ConfigureAwait(false);
            if (scope.ServiceProvider.GetService(type) is not DbContext context)
            {
                continue;
            }

            scope.ServiceProvider.GetRequiredService<OperationContext>().Initialize(DataScope.Global);
            await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void EnsureListened(WebApplication application, Uri? httpAddress, Uri? grpcAddress)
    {
        var addresses = BoundLoopback.ObservedAddresses(application);
        var bound = addresses.Select(static value => Uri.TryCreate(value, UriKind.Absolute, out var address) ? address : null).OfType<Uri>().ToArray();
        foreach (var expected in new[] { httpAddress, grpcAddress })
        {
            if (expected is not null && !bound.Any(actual => BoundLoopback.IsLoopback(actual, expected.Scheme)
                && string.Equals(actual.Host, expected.Host, StringComparison.Ordinal) && actual.Port == expected.Port))
            {
                throw new InvalidOperationException(
                    "The host did not bind the fixture address " + expected + "; actual: " + string.Join(", ", addresses));
            }
        }
    }
}
