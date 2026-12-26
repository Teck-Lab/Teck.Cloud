using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Teck.Cloud.Commerce.Gateway.Composition;
using Teck.Cloud.Commerce.Gateway.Errors;
using Teck.Cloud.Commerce.Gateway.Http;
using Yarp.ReverseProxy.Configuration;
using Yarp.ReverseProxy.Transforms;

namespace Teck.Cloud.Commerce.Gateway.Proxy;

/// <summary>Wires one public edge as a pure YARP proxy over the fixed Orders HTTP cluster.</summary>
public static partial class CommerceEdgeProxyExtensions
{
    private const string OrdersDestinationId = "orders";

    /// <summary>Registers the customer edge proxy and its organization-preserving token exchange.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Validated Orders HTTP origin and transport.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddCustomerCommerceEdge(this IServiceCollection services, CommerceGatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        _ = services.AddScoped<IOrdersHttpTokenExchange, CustomerOrdersHttpTokenExchange>();
        return AddCommerceEdgeProxy(services, options, CustomerCommerceRoutes.PublicRoutes);
    }

    /// <summary>Registers the admin edge proxy and its scope-free staff token exchange.</summary>
    /// <param name="services">Host registrations.</param>
    /// <param name="options">Validated Orders HTTP origin and transport.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddAdminCommerceEdge(this IServiceCollection services, CommerceGatewayOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        _ = services.AddScoped<IOrdersHttpTokenExchange, AdminOrdersHttpTokenExchange>();
        return AddCommerceEdgeProxy(services, options, AdminCommerceRoutes.PublicRoutes);
    }

    /// <summary>Adds the exact route match, policy and destination without retries or extra proxy verbs.</summary>
    /// <param name="app">The edge pipeline.</param>
    /// <returns>The pipeline.</returns>
    public static IApplicationBuilder UseCommerceEdgeProxy(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(CommerceEdgeProxyMiddleware.InvokeAsync);
    }

    private static IServiceCollection AddCommerceEdgeProxy(
        IServiceCollection services,
        CommerceGatewayOptions options,
        IReadOnlyList<CommerceEdgeRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(routes);
        ValidateRoutes(routes);
        _ = services.AddSingleton(options);

        // A live Kestrel rebind could replace the validated socket before admission sees the change.
        _ = services.AddOptions<KestrelServerOptions>().Configure<IConfiguration>(static (server, configuration) =>
            _ = server.Configure(configuration.GetSection("Kestrel"), reloadOnChange: false));

        // The listener and routes are fixed at startup; changes to the downstream transport still close admission.
        _ = services.AddSingleton(provider => new CommerceEdgeAdmission(
            options,
            provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>(),
            provider.GetRequiredService<ILogger<CommerceEdgeAdmission>>()));
        _ = services.AddSingleton<IStartupFilter>(provider =>
            new CommerceEdgeAdmissionStartupFilter(provider.GetRequiredService<CommerceEdgeAdmission>()));
        _ = services.AddHostedService<CommerceEdgeListenerStartup>();

        var proxy = services.AddReverseProxy().LoadFromMemory(RouteConfigs(routes), [OrdersCluster(options)]);
        _ = proxy.AddTransforms(transform =>
        {
            transform.UseDefaultForwarders = false;
            _ = transform.AddRequestTransform(CommerceEdgeProxyTransforms.ApplyRequestAsync);
            _ = transform.AddResponseTransform(CommerceEdgeProxyTransforms.ApplyResponseAsync);
        });
        return services;
    }

    private static void ValidateRoutes(IReadOnlyList<CommerceEdgeRoute> routes)
    {
        var routeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in routes)
        {
            var frozen = CommerceEdgeRouteTable.Find(route.RouteId);
            if (!routeIds.Add(route.RouteId)
                || frozen is null
                || !string.Equals(frozen.Method, route.Method, StringComparison.Ordinal)
                || !string.Equals(frozen.Path, route.Path, StringComparison.Ordinal)
                || !string.Equals(frozen.ClusterId, route.ClusterId, StringComparison.Ordinal)
                || !string.Equals(frozen.AuthorizationPolicy, route.AuthorizationPolicy, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "The Commerce edge route '" + route.RouteId + "' does not match the frozen route table.");
            }
        }
    }

    private static RouteConfig[] RouteConfigs(IReadOnlyList<CommerceEdgeRoute> routes)
    {
        var configs = new RouteConfig[routes.Count];
        for (var index = 0; index < routes.Count; index++)
        {
            var route = routes[index];
            configs[index] = new RouteConfig
            {
                RouteId = route.RouteId,
                ClusterId = route.ClusterId,
                AuthorizationPolicy = route.AuthorizationPolicy,
                Match = new RouteMatch
                {
                    Path = route.Path,
                    Methods = [route.Method],
                },
            };
        }

        return configs;
    }

    private static ClusterConfig OrdersCluster(CommerceGatewayOptions options)
    {
        var destinations = new Dictionary<string, DestinationConfig>(StringComparer.Ordinal)
        {
            [OrdersDestinationId] = new DestinationConfig { Address = options.OrdersHttpAddress.AbsoluteUri },
        };
        return new ClusterConfig
        {
            ClusterId = CommerceEdgeRouteTable.OrdersClusterId,
            Destinations = destinations,
        };
    }

    /// <summary>Owns the fail-closed route admission state for the installed startup snapshot.</summary>
    private sealed partial class CommerceEdgeAdmission : IDisposable
    {
        private readonly IConfiguration _configuration;
        private readonly IHostEnvironment _environment;
        private readonly ILogger _logger;
        private readonly IDisposable? _subscription;
        private readonly Lock _reloadGate = new();
        private BoundListener? _listener;
        private bool _open;

        internal CommerceEdgeAdmission(
            CommerceGatewayOptions installed,
            IConfiguration configuration,
            IHostEnvironment environment,
            ILogger<CommerceEdgeAdmission> logger)
        {
            ArgumentNullException.ThrowIfNull(installed);
            ArgumentNullException.ThrowIfNull(configuration);
            ArgumentNullException.ThrowIfNull(environment);
            ArgumentNullException.ThrowIfNull(logger);
            Installed = installed;
            _configuration = configuration;
            _environment = environment;
            _logger = logger;
            ValidateConfiguredListener(listener: null);
            Volatile.Write(ref _open, SnapshotStillApplies());
            _subscription = ChangeToken.OnChange(configuration.GetReloadToken, Reload);
        }

        public CommerceGatewayOptions Installed { get; }

        public bool IsOpen => Volatile.Read(ref _open);

        /// <inheritdoc/>
        public void Dispose() => _subscription?.Dispose();

        internal void Bind(IServer server)
        {
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
            if (addresses is not { Count: 1 })
            {
                throw new InvalidOperationException("The Commerce edge requires exactly one effective HTTPS listener.");
            }

            var origin = ParseHttpsOrigin(addresses.Single());
            _ = IPAddress.TryParse(origin.Host, out var address);
            if (origin.Port == 0 || (address is null && !IsLoopbackName(origin.Host)))
            {
                throw new InvalidOperationException("The Commerce edge requires an effective TCP HTTPS listener.");
            }

            var listener = new BoundListener(origin.Port, address);
            lock (_reloadGate)
            {
                ValidateConfiguredListener(listener);
                Volatile.Write(ref _listener, listener);
            }
        }

        internal bool Admits(HttpContext context)
        {
            var listener = Volatile.Read(ref _listener);
            return listener is not null
                && context.Features.Get<ITlsHandshakeFeature>() is not null
                && context.Connection.LocalPort == listener.Port
                && context.Connection.LocalIpAddress is { } local
                && MatchesAddress(listener.Address, local);
        }

        [LoggerMessage(
            EventId = 1,
            Level = LogLevel.Error,
            Message = "The Commerce edge configuration reload was rejected; proxy admission is closed: {Reason}")]
        private static partial void ConfigurationReloadRejected(ILogger logger, string reason);

        private static Uri ParseHttpsOrigin(string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var url)
            && url.UserInfo.Length == 0
            && url.Query.Length == 0
            && url.Fragment.Length == 0
            && string.Equals(url.AbsolutePath, "/", StringComparison.Ordinal)
            && string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                ? url
                : throw new InvalidOperationException(
                    "Commerce edge listeners must be absolute HTTPS origins without path, query, fragment or user information.");

        private static bool IsLoopbackName(string host) =>
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

        private static bool MatchesAddress(IPAddress? address, IPAddress local)
        {
            if (address is null)
            {
                return IPAddress.IsLoopback(local);
            }

            var normalized = local.IsIPv4MappedToIPv6 ? local.MapToIPv4() : local;
            return address.Equals(IPAddress.IPv6Any)
                || (address.Equals(IPAddress.Any) && normalized.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                || address.Equals(normalized);
        }

        private void Reload()
        {
            lock (_reloadGate)
            {
                Volatile.Write(ref _open, SnapshotStillApplies());
            }
        }

        private bool SnapshotStillApplies()
        {
            try
            {
                var current = CommerceGatewayOptions.Load(_configuration, _environment);
                return string.Equals(
                        current.OrdersHttpAddress.AbsoluteUri,
                        Installed.OrdersHttpAddress.AbsoluteUri,
                        StringComparison.Ordinal)
                    && current.Transport == Installed.Transport;
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                ConfigurationReloadRejected(_logger, error.Message);
                return false;
            }
        }

        private void ValidateConfiguredListener(BoundListener? listener)
        {
            var urls = _configuration["urls"];
            if (string.IsNullOrWhiteSpace(urls))
            {
                return;
            }

            var configured = ParseHttpsOrigin(urls.Trim());
            if (listener is not null && ((configured.Port != 0 && configured.Port != listener.Port)
                || (IPAddress.TryParse(configured.Host, out var address) && !address.Equals(listener.Address))
                || (IsLoopbackName(configured.Host) && listener.Address is { } effective && !IPAddress.IsLoopback(effective))))
            {
                throw new InvalidOperationException("The effective Commerce edge listener does not match the configured HTTPS origin.");
            }
        }

        private sealed record BoundListener(int Port, IPAddress? Address);
    }

    /// <summary>Validates Kestrel's effective addresses after binding, including an OS-assigned port.</summary>
    /// <param name="server">The running edge server.</param>
    /// <param name="admission">The admission state to bind to the listener.</param>
    private sealed class CommerceEdgeListenerStartup(IServer server, CommerceEdgeAdmission admission) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken)
        {
            admission.Bind(server);
            return Task.CompletedTask;
        }

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Rejects every request before credential parsing on a listener the transport policy forbids.</summary>
    /// <param name="admission">The installed edge admission state.</param>
    private sealed class CommerceEdgeAdmissionStartupFilter(CommerceEdgeAdmission admission) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            ArgumentNullException.ThrowIfNull(next);
            return app =>
            {
                _ = app.Use((context, nextMiddleware) =>
                    InvokeAsync(context, nextMiddleware, admission));
                next(app);
            };
        }

        private static async Task InvokeAsync(
            HttpContext context,
            RequestDelegate next,
            CommerceEdgeAdmission admission)
        {
            if (!admission.Admits(context))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentLength = 0;
                return;
            }

            if (!admission.IsOpen)
            {
                await CommerceHttpResults.WriteProblemAsync(context, CommerceProblemFactory.DependencyUnavailable())
                    .ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        }
    }
}
