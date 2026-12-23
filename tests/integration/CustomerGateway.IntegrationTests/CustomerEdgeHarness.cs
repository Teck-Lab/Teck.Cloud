using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharedKernel.Core.MultiTenancy;
using SharedKernel.Infrastructure.Auth;
using Shouldly;
using WireMock;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Settings;
using Yarp.ReverseProxy.Configuration;
using CustomerGatewayHostApi = Teck.Cloud.Commerce.CustomerGateway.Host.CustomerGatewayHost;

namespace CustomerGateway.IntegrationTests;

/// <summary>Owns one HTTPS customer edge, one scripted loopback Orders HTTP upstream, and the outbound exchange witness.</summary>
internal sealed class CustomerEdgeHarness : IAsyncDisposable
{
    internal const string OrdersPath = "/v1/commerce/orders";
    internal const string DetailPath = OrdersPath + "/22222222-2222-4222-8222-222222222222";

    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private readonly EdgeLifetime _edge;
    private readonly OrdersLifetime _orders;
    private readonly ConcurrentQueue<ExchangeObservation> _exchanges;
    private readonly SocketsHttpHandler _handler;

    private CustomerEdgeHarness(EdgeLifetime edge, OrdersLifetime orders, ConcurrentQueue<ExchangeObservation> exchanges, Uri ordersAddress)
    {
        _edge = edge;
        _orders = orders;
        _exchanges = exchanges;
        OrdersAddress = ordersAddress;
        var address = BoundLoopback.Read(edge.Application, Uri.UriSchemeHttps);
        _handler = CommerceEdgeTls.CreateHandler();
        Client = new HttpClient(_handler, disposeHandler: false)
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    internal HttpClient Client { get; }

    internal Uri OrdersAddress { get; }

    internal IProxyConfig ProxyConfig => _edge.Application.Services.GetRequiredService<IProxyConfigProvider>().GetConfig();

    internal ICollection<string> ListenerAddresses => BoundLoopback.ObservedAddresses(_edge.Application);

    internal int Exchanges => _exchanges.Count;

    internal IEnumerable<ExchangeObservation> ExchangeRequests => _exchanges;

    internal IEnumerable<IRequestMessage> Requests => _orders.Server.LogEntries.Select(entry =>
        entry.RequestMessage ?? throw new InvalidOperationException("Missing WireMock request log data."));

    internal IEnumerable<string> RawTargets => _orders.RawTargets;

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        Client.Dispose();
        _handler.Dispose();
        return CommerceFixtureCleanup.DisposeAsync(_edge, _orders);
    }

    internal static Task<CustomerEdgeHarness> StartAsync(
        CommerceKeycloakFixture keycloak,
        CancellationToken cancellationToken,
        bool wrongClientSecret = false) =>
        StartAsync(
            keycloak.CustomerA.TenantId,
            orders =>
            {
                var args = CommerceTestConfiguration.CustomerGateway(keycloak, orders);
                if (wrongClientSecret)
                {
                    var secret = Array.FindIndex(args, arg => arg.StartsWith("--Commerce:Identity:ClientSecret=", StringComparison.Ordinal));
                    args[secret] = "--Commerce:Identity:ClientSecret=" + RandomNumberGenerator.GetHexString(48);
                }

                return args;
            },
            cancellationToken);

    [SuppressMessage("Reliability", "CA2000", Justification = "The harness owns both lifetimes on success; fixture cleanup disposes both on failure.")]
    internal static async Task<CustomerEdgeHarness> StartAsync(
        Guid tenantId,
        Func<Uri, string[]> identitySettings,
        CancellationToken cancellationToken)
    {
        var rawTargets = new ConcurrentQueue<string>();
        var ordersSettings = new WireMockServerSettings
        {
            Urls = ["http://127.0.0.1:0"],
            StartTimeout = (int)StartupTimeout.TotalMilliseconds,
            AllowBodyForAllHttpMethods = true,
            DisableJsonBodyParsing = true,
            DisableRequestBodyDecompressing = true,
            PreWireMockMiddlewareInit = app => _ = ((IApplicationBuilder)app).Use((context, next) =>
            {
                // WireMock exposes a parsed Uri; Kestrel's target preserves original escaping and ordering.
                rawTargets.Enqueue(context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? string.Empty);
                return next(context);
            }),
        };
        var orders = new OrdersLifetime(WireMockServer.Start(ordersSettings), rawTargets);
        EdgeLifetime? edge = null;
        try
        {
            var actualPort = orders.Server.Ports.ShouldHaveSingleItem();
            var ordersAddress = new Uri("http://127.0.0.1:" + actualPort.ToString(CultureInfo.InvariantCulture));
            BoundLoopback.IsLoopback(ordersAddress, Uri.UriSchemeHttp).ShouldBeTrue();
            var exchanges = new ConcurrentQueue<ExchangeObservation>();
            var args = identitySettings(ordersAddress);
            var application = CustomerGatewayHostApi.Build(
                [
                    .. args,
                    "--Commerce:Directory:RedisConnectionString=127.0.0.1:1",
                    "--Commerce:Directory:StandaloneRedis=true",
                    "--Commerce:Directory:ReaderClientId=tenant-reader",
                    "--Commerce:Directory:ReaderSecret=" + RandomNumberGenerator.GetHexString(48),
                ],
                builder =>
                {
                    CommerceEdgeTls.Configure(builder);
                    _ = builder.Services.RemoveAll<ITenantDirectory>();
                    _ = builder.Services.AddSingleton<ITenantDirectory>(new ActiveTenantDirectory(tenantId));

                    // Observe the product's real OAuth client; do not intercept issuer discovery or substitute exchange.
                    _ = builder.Services.AddHttpClient(nameof(OAuthTokenClient))
                        .AddHttpMessageHandler(() => new ExchangeObserver(exchanges));
                });
            edge = new EdgeLifetime(application);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(StartupTimeout);
            await application.StartAsync(startup.Token).ConfigureAwait(false);
            return new CustomerEdgeHarness(edge, orders, exchanges, ordersAddress);
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, edge, orders).ConfigureAwait(false);
            throw;
        }
    }

    internal static HttpRequestMessage Request(HttpMethod method, string target, string? bearer = null, string? body = null)
    {
        var request = new HttpRequestMessage(method, target);
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return request;
    }

    internal static string? Header(IRequestMessage request, string name) => request.Headers?
        .SingleOrDefault(header => string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase)).Value?
        .ShouldHaveSingleItem();

    internal static async Task AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode expectedStatus,
        string expectedCode,
        CancellationToken cancellationToken)
    {
        response.StatusCode.ShouldBe(expectedStatus);
        (response.Content.Headers.ContentType?.MediaType).ShouldBe("application/problem+json");
        response.Headers.CacheControl.ShouldNotBeNull().NoStore.ShouldBeTrue();
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        using var problem = JsonDocument.Parse(bytes);
        problem.RootElement.GetProperty("status").GetInt32().ShouldBe((int)expectedStatus);
        problem.RootElement.GetProperty("code").GetString().ShouldBe(expectedCode);
    }

    internal void StopOrders() => _orders.Stop();

    internal void Respond(string method, string path, int status, string body, string mediaType = "application/json", params (string Name, string Value)[] headers)
    {
        var response = Response.Create().WithStatusCode(status).WithHeader("Content-Type", mediaType).WithBody(body);
        foreach (var (name, value) in headers)
        {
            _ = response.WithHeader(name, value);
        }

        _orders.Server.Given(WireMock.RequestBuilders.Request.Create().WithPath(path).UsingMethod(method)).RespondWith(response);
    }

    internal readonly record struct ExchangeObservation(string? GrantType, string? Audience, string? Scope, string? ClientId);

    private sealed class EdgeLifetime(WebApplication application) : IAsyncDisposable
    {
        internal WebApplication Application { get; } = application;

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            using var shutdown = new CancellationTokenSource(ShutdownTimeout);
            await CommerceFixtureCleanup.StopAndDisposeAsync(Application, shutdown.Token).ConfigureAwait(false);
        }
    }

    private sealed class OrdersLifetime(WireMockServer server, ConcurrentQueue<string> rawTargets) : IAsyncDisposable
    {
        private int _stopped;

        internal WireMockServer Server { get; } = server;

        internal IEnumerable<string> RawTargets { get; } = rawTargets;

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            using (Server)
            {
                await Task.Run(Stop, CancellationToken.None).WaitAsync(ShutdownTimeout, CancellationToken.None).ConfigureAwait(false);
            }
        }

        internal void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 0)
            {
                Server.Stop();
            }
        }
    }

    private sealed class ExchangeObserver(ConcurrentQueue<ExchangeObservation> exchanges) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            exchanges.Enqueue(await ObserveAsync(request.Content, cancellationToken).ConfigureAwait(false));
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        private static async Task<ExchangeObservation> ObserveAsync(HttpContent? content, CancellationToken cancellationToken)
        {
            if (content is null || !string.Equals(content.Headers.ContentType?.MediaType, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            {
                return default;
            }

            // ReadAsStringAsync buffers the content for the real transport; only decode and retain allowlisted values.
            var form = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var observation = default(ExchangeObservation);
            foreach (var field in new QueryStringEnumerable(form))
            {
                observation = field.DecodeName().Span switch
                {
                    "grant_type" => observation with { GrantType = field.DecodeValue().ToString() },
                    "audience" => observation with { Audience = field.DecodeValue().ToString() },
                    "scope" => observation with { Scope = field.DecodeValue().ToString() },
                    "client_id" => observation with { ClientId = field.DecodeValue().ToString() },
                    _ => observation,
                };
            }

            return observation;
        }
    }

    private sealed class ActiveTenantDirectory(Guid activeTenantId) : ITenantDirectory
    {
        /// <inheritdoc/>
        public Task<bool> IsActiveAsync(string tenantId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Guid.TryParseExact(tenantId, "D", out var candidate) && candidate == activeTenantId);
        }
    }
}
