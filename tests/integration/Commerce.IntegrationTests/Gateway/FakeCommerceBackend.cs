using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Commerce.IntegrationTests.Gateway;

/// <summary>Controllable Orders HTTP edge and private v2 Licensing gRPC endpoint for the customer gateway matrix.</summary>
internal sealed class FakeCommerceBackend : IAsyncDisposable
{
    private readonly WebApplication _http;
    private readonly WebApplication _grpc;

    private FakeCommerceBackend(WebApplication http, WebApplication grpc, Uri httpAddress, Uri grpcAddress, CommerceCallRecorder recorder)
    {
        _http = http;
        _grpc = grpc;
        HttpAddress = httpAddress;
        GrpcAddress = grpcAddress;
        Recorder = recorder;
    }

    internal Uri HttpAddress { get; }

    internal Uri GrpcAddress { get; }

    internal CommerceCallRecorder Recorder { get; }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _http.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await _http.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await _grpc.StopAsync(CancellationToken.None).ConfigureAwait(false);
                await _grpc.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static async Task<FakeCommerceBackend> StartAsync(FakeCommerceScript script, CancellationToken cancellationToken)
    {
        var recorder = new CommerceCallRecorder();
        var grpc = GrpcApplication(script, recorder);
        WebApplication? http = null;
        try
        {
            await grpc.StartAsync(cancellationToken).ConfigureAwait(false);
            var grpcAddress = BoundAddress(grpc);
            http = HttpApplication(script, recorder, grpcAddress);
            await http.StartAsync(cancellationToken).ConfigureAwait(false);
            return new FakeCommerceBackend(http, grpc, BoundAddress(http), grpcAddress, recorder);
        }
        catch
        {
            if (http is not null)
            {
                await http.DisposeAsync().ConfigureAwait(false);
            }

            await grpc.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static WebApplication GrpcApplication(FakeCommerceScript script, CommerceCallRecorder recorder)
    {
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        _ = builder.Services.AddGrpc();
        _ = builder.Services.AddSingleton(script);
        _ = builder.Services.AddSingleton(recorder);
        var application = builder.Build();
        _ = application.MapGrpcService<FakeLicensingService>();
        return application;
    }

    private static WebApplication HttpApplication(FakeCommerceScript script, CommerceCallRecorder recorder, Uri grpcAddress)
    {
        var builder = WebApplication.CreateSlimBuilder();
        _ = builder.WebHost.ConfigureKestrel(options =>
            options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1));
        var application = builder.Build();
        new FakeOrdersService(script, recorder, grpcAddress).Map(application);
        return application;
    }

    private static Uri BoundAddress(WebApplication application)
    {
        var feature = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()
            ?? throw new InvalidOperationException("The fake commerce server exposes no bound address.");
        return new Uri(feature.Addresses.Single());
    }
}
