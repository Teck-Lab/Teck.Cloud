using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Identity.Protocol;

internal sealed class IdentityCallback : IAsyncDisposable
{
    private const string CallbackPath = "/mfa-callback";
    private readonly WebApplication _application;
    private readonly Uri _boundCallback;

    private IdentityCallback(WebApplication application)
    {
        _application = application;
        _boundCallback = new UriBuilder(application.Urls.Single()) { Path = CallbackPath }.Uri;
        RedirectUri = new UriBuilder(_boundCallback) { Host = "localhost" }.Uri.AbsoluteUri;
    }

    internal enum Readiness
    {
        Unknown = 0,
        Ready = 1,
        NotReady = 2,
    }

    internal string RedirectUri { get; }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _application.DisposeAsync();

    internal static async Task<IdentityCallback> StartAsync(CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateBuilder();

        // Authorization codes in callback query strings must not enter test logs.
        _ = builder.Logging.ClearProviders();
        _ = builder.WebHost.UseUrls("http://127.0.0.1:0");
        var application = builder.Build();
        _ = application.MapGet(CallbackPath, () => Results.Text("Identity callback received"));
        await application.StartAsync(cancellationToken).ConfigureAwait(false);
        return new IdentityCallback(application);
    }

    internal async Task<Readiness> ProbeReadinessAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
        };
        using var client = new HttpClient(handler, disposeHandler: false);
        try
        {
            using var response = await client.GetAsync(_boundCallback, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return response.StatusCode == HttpStatusCode.OK ? Readiness.Ready : Readiness.NotReady;
        }
        catch (HttpRequestException exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return exception.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused }
                ? Readiness.NotReady
                : Readiness.Unknown;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Readiness.Unknown;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return Readiness.Unknown;
        }
    }
}
