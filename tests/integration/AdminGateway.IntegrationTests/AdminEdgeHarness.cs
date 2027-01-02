using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Teck.Cloud.Commerce.Contracts;
using WireMock;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Settings;
using AdminGatewayHostApi = Teck.Cloud.Commerce.AdminGateway.Host.AdminGatewayHost;

namespace AdminGateway.IntegrationTests;

/// <summary>Hosts the real Admin edge over TLS and records its calls to a scripted Orders HTTP origin.</summary>
internal sealed class AdminEdgeHarness : IAsyncDisposable
{
    internal const string ListenerKey = "Kestrel:Endpoints:Commerce:Url";
    internal const string ResponseBody = "{\n  \"source\": \"orders-http\", \"sequence\": [2, 1]\n}\n";

    private readonly EdgeHost _host;
    private readonly OrdersUpstream _orders;
    private readonly IdentityTraffic _identityTraffic;
    private readonly SocketsHttpHandler _handler;

    private AdminEdgeHarness(EdgeHost host, OrdersUpstream orders, Uri ordersAddress, IdentityTraffic identityTraffic, ConfigurationManager configuration)
    {
        _host = host;
        _orders = orders;
        OrdersAddress = ordersAddress;
        _identityTraffic = identityTraffic;
        Configuration = configuration;
        Address = EffectiveAddress;
        _handler = CommerceEdgeTls.CreateHandler();
        Client = new HttpClient(_handler, disposeHandler: false) { BaseAddress = Address, Timeout = TimeSpan.FromSeconds(15) };
    }

    internal HttpClient Client { get; }

    internal Uri Address { get; }

    internal Uri OrdersAddress { get; }

    internal Uri EffectiveAddress => BoundLoopback.Read(_host.Application, Uri.UriSchemeHttps);

    internal IServiceProvider Services => _host.Application.Services;

    internal ConfigurationManager Configuration { get; }

    internal int TokenExchanges => _identityTraffic.ReadCount();

    internal IReadOnlyList<IRequestMessage> Requests =>
        [.. _orders.Server.LogEntries.Select(static entry => entry.RequestMessage ?? throw new InvalidOperationException("An upstream log entry did not record its request."))];

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        Client.Dispose();
        _handler.Dispose();
        return CommerceFixtureCleanup.DisposeAsync(_host, _orders);
    }

    internal static Task<AdminEdgeHarness> StartAsync(CommerceKeycloakFixture keycloak, CancellationToken cancellationToken) =>
        StartAsync(address => CommerceTestConfiguration.AdminGateway(keycloak, address), cancellationToken);

    internal static Task<AdminEdgeHarness> StartAsync(
        AdminIdentityStub identity,
        CancellationToken cancellationToken,
        string environment = "Testing",
        bool namedListener = false,
        bool passwordPreview = false,
        bool isolatedPreview = false) =>
        StartAsync(
            address =>
            {
                var args = HostArguments(environment, "IsolatedDevelopment", address.AbsoluteUri, identity.Origin, AdminIdentityStub.Realm, identity.ClientSecret);
                if (passwordPreview || isolatedPreview)
                {
                    args = [.. args, "--Commerce:Identity:IsolatedPreview=true"];
                }

                return passwordPreview
                    ? [.. args, "--Commerce:Identity:LocalPasswordSignIn=true"]
                    : args;
            },
            cancellationToken,
            namedListener);

    internal static string[] HostArguments(
        string environment,
        string transport,
        string ordersAddress,
        Uri? identityOrigin = null,
        string realm = "teck-local",
        string clientSecret = "fixture-edge-client-secret")
    {
        identityOrigin ??= new Uri("http://127.0.0.1:1");
        var identityTransport = string.Equals(environment, "Production", StringComparison.Ordinal) ? "Https" : "IsolatedDevelopment";
        if (string.Equals(identityTransport, "Https", StringComparison.Ordinal))
        {
            identityOrigin = new Uri("https://identity.example.test/");
        }

        var issuer = new Uri(identityOrigin, "realms/" + realm);
        return
        [
            "--environment=" + environment,
            "--urls=https://127.0.0.1:0",
            "--Commerce:ServiceTransport=" + transport,
            "--Commerce:Orders:HttpAddress=" + ordersAddress,
            "--Commerce:Identity:ServerUrl=" + identityOrigin.AbsoluteUri,
            "--Commerce:Identity:Realm=" + realm,
            "--Commerce:Identity:PublicIssuer=" + issuer.AbsoluteUri,
            "--Commerce:Identity:Transport=" + identityTransport,
            "--Commerce:Identity:TokenEndpoint=" + issuer.AbsoluteUri + "/protocol/openid-connect/token",
            "--Commerce:Identity:ClientId=" + CommerceAuth.AdminEdgeClientId,
            "--Commerce:Identity:ClientSecret=" + clientSecret,
        ];
    }

    internal static string? Header(IRequestMessage request, string name) => request.Headers?
        .Where(header => string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
        .SelectMany(static header => header.Value)
        .SingleOrDefault();

    internal static HttpRequestMessage Request(HttpMethod method, string path, string? token = null, string? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return request;
    }

    internal void Reply(HttpStatusCode status, string body, string mediaType = "application/json", string? location = null) =>
        _orders.Reply(status, body, mediaType, location);

    internal void Reload(string key, string value)
    {
        Configuration[key] = value;
        ((IConfigurationRoot)Configuration).Reload();
    }

    private static async Task<AdminEdgeHarness> StartAsync(
        Func<Uri, string[]> arguments,
        CancellationToken cancellationToken,
        bool namedListener = false)
    {
        var orders = OrdersUpstream.Start();
        EdgeHost? host = null;
        try
        {
            orders.Reply(HttpStatusCode.OK, ResponseBody, "application/json", location: null);
            var ordersAddress = orders.ReadAddress();
            ConfigurationManager? configuration = null;
            var traffic = new IdentityTraffic();
            var application = AdminGatewayHostApi.Build(arguments(ordersAddress), builder =>
            {
                CommerceEdgeTls.Configure(builder);
                _ = builder.Services.AddTransient<IHttpMessageHandlerBuilderFilter>(_ => traffic);
                configuration = builder.Configuration;
                _ = configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal));
                if (namedListener)
                {
                    configuration["urls"] = "https://" + CommerceEdgeTls.LoopbackHost + ":0";
                    configuration[ListenerKey] = "https://127.0.0.1:0";
                }
            });
            host = new EdgeHost(application);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startup.CancelAfter(TimeSpan.FromSeconds(20));
            await application.StartAsync(startup.Token).ConfigureAwait(false);
            return new AdminEdgeHarness(host, orders, ordersAddress, traffic, configuration!);
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, host, orders).ConfigureAwait(false);
            throw;
        }
    }

    private sealed class EdgeHost(WebApplication application) : IAsyncDisposable
    {
        internal WebApplication Application => application;

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await CommerceFixtureCleanup.StopAndDisposeAsync(application, timeout.Token).ConfigureAwait(false);
        }
    }

    private sealed class OrdersUpstream(WireMockServer server) : IAsyncDisposable
    {
        internal WireMockServer Server => server;

        /// <inheritdoc/>
        public ValueTask DisposeAsync()
        {
            server.Dispose();
            return ValueTask.CompletedTask;
        }

        internal static OrdersUpstream Start() => new(WireMockServer.Start(new WireMockServerSettings
        {
            Urls = ["http://127.0.0.1:0"],
            StartTimeout = 10_000,
        }));

        internal Uri ReadAddress()
        {
            var port = server.Ports.Single();
            var origin = new Uri("http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture));
            return BoundLoopback.IsLoopback(origin, Uri.UriSchemeHttp)
                ? origin
                : throw new InvalidOperationException("The Orders stub must be bound to a nonzero loopback HTTP port.");
        }

        internal void Reply(HttpStatusCode status, string body, string mediaType, string? location)
        {
            server.ResetMappings();
            var response = Response.Create().WithStatusCode((int)status).WithHeader("Content-Type", mediaType).WithBody(body);
            if (location is not null)
            {
                _ = response.WithHeader("Location", location);
            }

            server.Given(WireMock.RequestBuilders.Request.Create().WithPath("/*").UsingAnyMethod()).RespondWith(response);
        }
    }

    private sealed class IdentityTraffic : IHttpMessageHandlerBuilderFilter
    {
        private int _count;

        /// <inheritdoc/>
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            builder.AdditionalHandlers.Add(new IdentityRequestCounter(this));
        };

        internal int ReadCount() => Volatile.Read(ref _count);

        private sealed class IdentityRequestCounter(IdentityTraffic owner) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method == HttpMethod.Post
                    && request.RequestUri?.AbsolutePath.EndsWith("/protocol/openid-connect/token", StringComparison.Ordinal) == true)
                {
                    _ = Interlocked.Increment(ref owner._count);
                }

                return base.SendAsync(request, cancellationToken);
            }
        }
    }
}
