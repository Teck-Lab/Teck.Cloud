using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Commerce.IntegrationTests.Gateway;

/// <summary>A scripted v2 Licensing gRPC listener that can replace the real process on its address.</summary>
internal sealed class FakeLicensingServer : IAsyncDisposable
{
    private readonly WebApplication _application;

    private FakeLicensingServer(WebApplication application, CommerceCallRecorder recorder)
    {
        _application = application;
        Recorder = recorder;
    }

    internal CommerceCallRecorder Recorder { get; }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _application.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await _application.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Starts the fake service on one already-reserved loopback HTTP/2 address.</summary>
    /// <param name="address">The real Licensing listener address.</param>
    /// <param name="script">Scripted license replies.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The running fake listener.</returns>
    internal static async Task<FakeLicensingServer> StartAsync(
        Uri address,
        FakeCommerceScript script,
        CancellationToken cancellationToken)
    {
        var recorder = new CommerceCallRecorder();
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, address.Port, listen => listen.Protocols = HttpProtocols.Http2));
        _ = builder.Services.AddGrpc();
        _ = builder.Services.AddSingleton(script);
        _ = builder.Services.AddSingleton(recorder);
        var application = builder.Build();
        _ = application.MapGrpcService<FakeLicensingService>();
        await application.StartAsync(cancellationToken).ConfigureAwait(false);
        return new FakeLicensingServer(application, recorder);
    }
}
