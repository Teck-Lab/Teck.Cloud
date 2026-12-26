using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Teck.Cloud.Commerce.Licensing.V2;
using LicensingService = Teck.Cloud.Commerce.Licensing.V2.Licensing;

namespace Orders.IntegrationTests;

/// <summary>A loopback HTTP/2 server for the typed Orders-to-Licensing calls.</summary>
/// <param name="application">The running gRPC application.</param>
/// <param name="listener">The reserved loopback socket.</param>
internal sealed class OrdersLicensingServer(WebApplication application, OwnedLoopbackListener listener) : IAsyncDisposable
{
    internal Uri Address => listener.Address;

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => CommerceFixtureCleanup.DisposeAsync(new RunningApplication(application), listener);

    internal static async Task<OrdersLicensingServer> StartAsync(OrdersLicenseScript script, CancellationToken cancellationToken)
    {
        var bind = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
        RunningApplication? running = null;
        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            _ = builder.WebHost.ConfigureKestrel(options =>
                options.Listen(bind.EndPoint, endpoint => endpoint.Protocols = HttpProtocols.Http2));
            _ = builder.Services.AddGrpc();
            _ = builder.Services.AddSingleton(script);
            OwnedLoopbackListener.Attach(builder.Services, bind);
#pragma warning disable CA2000 // Ownership transfers to the running server or the failure cleanup below.
            var app = builder.Build();
            running = new RunningApplication(app);
#pragma warning restore CA2000
            _ = app.MapGrpcService<ScriptedLicensing>();
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
            return new OrdersLicensingServer(app, bind);
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, running, bind).ConfigureAwait(false);
            throw;
        }
    }

    private sealed class RunningApplication(WebApplication application) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await CommerceFixtureCleanup.StopAndDisposeAsync(application, timeout.Token).ConfigureAwait(false);
        }
    }

    private sealed class ScriptedLicensing(OrdersLicenseScript script) : LicensingService.LicensingBase
    {
        public override Task<GetCurrentLicenseResponse> GetCurrentLicense(GetCurrentLicenseRequest request, ServerCallContext context) =>
            script.LookupAsync(request, context);
    }
}
