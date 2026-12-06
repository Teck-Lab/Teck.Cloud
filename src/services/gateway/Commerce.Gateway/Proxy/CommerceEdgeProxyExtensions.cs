using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using SharedKernel.Infrastructure.Auth;
using Teck.Cloud.Commerce.Gateway.Composition;
using Teck.Cloud.Commerce.Gateway.Errors;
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

        // Admission is evaluated from the installed route/cluster snapshot. Configuration reloads can
        // never partially apply a new origin or transport to that snapshot: an invalid or changed reload
        // closes admission instead of continuing to serve the startup snapshot.
        _ = services.AddSingleton(provider => new CommerceEdgeAdmission(
            options,
            provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>(),
            provider.GetRequiredService<ILogger<CommerceEdgeAdmission>>()));
        _ = services.AddSingleton<IStartupFilter>(provider =>
            new CommerceEdgeAdmissionStartupFilter(provider.GetRequiredService<CommerceEdgeAdmission>()));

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
            Volatile.Write(ref _open, SnapshotStillApplies());
            _subscription = ChangeToken.OnChange(configuration.GetReloadToken, Reload);
        }

        internal CommerceGatewayOptions Installed { get; }

        internal bool AllowsIsolatedCleartextListener =>
            Installed.Transport == IdentityTransport.IsolatedDevelopment
            && IsTestingOrDevelopment();

        internal bool IsOpen => Volatile.Read(ref _open);

        /// <inheritdoc/>
        public void Dispose() => _subscription?.Dispose();

        [LoggerMessage(
            EventId = 1,
            Level = LogLevel.Error,
            Message = "The Commerce edge configuration reload was rejected; proxy admission is closed: {Reason}")]
        private static partial void ConfigurationReloadRejected(ILogger logger, string reason);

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
                ValidateConfiguredListeners();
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

        private void ValidateConfiguredListeners()
        {
            var urls = _configuration["urls"];
            if (string.IsNullOrWhiteSpace(urls))
            {
                return;
            }

            foreach (var value in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!Uri.TryCreate(value, UriKind.Absolute, out var url)
                    || url.UserInfo.Length != 0
                    || url.Query.Length != 0
                    || url.Fragment.Length != 0
                    || !string.Equals(url.AbsolutePath, "/", StringComparison.Ordinal)
                    || (!string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                        && !string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(
                        "Commerce edge listeners must be absolute HTTP(S) origins without path, query, fragment or user information.");
                }

                if (string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
                {
                    continue;
                }

                if (Installed.Transport != IdentityTransport.IsolatedDevelopment
                    || !IsTestingOrDevelopment()
                    || url.IsDefaultPort
                    || !IPAddress.TryParse(url.Host.Trim('[', ']'), out var address)
                    || !IPAddress.IsLoopback(address))
                {
                    throw new InvalidOperationException(
                        "A cleartext Commerce edge listener is permitted only as a literal 127.0.0.1 or ::1 URL"
                        + " with an explicit port under IsolatedDevelopment in Testing or Development.");
                }
            }
        }

        private bool IsTestingOrDevelopment() =>
            string.Equals(_environment.EnvironmentName, "Testing", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_environment.EnvironmentName, Environments.Development, StringComparison.OrdinalIgnoreCase);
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

        private static bool IsLoopback(IPAddress? address) =>
            address is not null
            && IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

        private static async Task InvokeAsync(
            HttpContext context,
            RequestDelegate next,
            CommerceEdgeAdmission admission)
        {
            if (!IsListenerAdmitted(context, admission))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentLength = 0;
                return;
            }

            if (!admission.IsOpen)
            {
                await CommerceEdgeProblems
                    .WriteAsync(context, CommerceProblemFactory.DependencyUnavailable())
                    .ConfigureAwait(false);
                return;
            }

            await next(context).ConfigureAwait(false);
        }

        private static bool IsListenerAdmitted(HttpContext context, CommerceEdgeAdmission admission) =>
            context.Request.IsHttps
            || (admission.AllowsIsolatedCleartextListener
                && IsLoopback(context.Connection.LocalIpAddress)
                && IsLoopback(context.Connection.RemoteIpAddress));
    }
}
