using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Identity.Protocol;

internal sealed class IdentityCallback : IAsyncDisposable
{
    private const string CallbackPath = "/mfa-callback";
    private readonly WebApplication _application;
    private readonly Uri? _boundCallback;

    private IdentityCallback(WebApplication application)
    {
        _application = application;
        _boundCallback = FindBoundCallback(application);
    }

    internal enum Readiness
    {
        Unknown = 0,
        Ready = 1,
        NotReady = 2,
    }

    /// <summary>Gets the browser redirect URI using the published address with host localhost; readiness never falls back to it.</summary>
    internal string RedirectUri => new UriBuilder(_application.Urls.Single()) { Host = "localhost", Path = CallbackPath }.Uri.AbsoluteUri;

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
        if (_boundCallback is not { } callback)
        {
            return Readiness.Unknown;
        }

        try
        {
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
                using var response = await client.GetAsync(callback, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return !deadline.IsCancellationRequested && response.StatusCode == HttpStatusCode.OK ? Readiness.Ready : Readiness.Unknown;
            }
            catch (HttpRequestException exception) when (!deadline.IsCancellationRequested &&
                exception.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Readiness.NotReady;
            }
        }
        catch (Exception exception)
        {
            _ = exception;
            cancellationToken.ThrowIfCancellationRequested();
            return Readiness.Unknown;
        }
    }

    private static Uri? FindBoundCallback(WebApplication application)
    {
        var addresses = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        return addresses is { Count: 1 } &&
            Uri.TryCreate(addresses.Single(), UriKind.Absolute, out var address) &&
            string.Equals(address.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            IPAddress.TryParse(address.DnsSafeHost, out var ip) &&
            IPAddress.IsLoopback(ip) &&
            address.Port > 0 &&
            address.UserInfo.Length == 0 &&
            address.Query.Length == 0 &&
            address.Fragment.Length == 0
            ? new UriBuilder(Uri.UriSchemeHttp, ip.ToString(), address.Port, CallbackPath).Uri
            : null;
    }
}
