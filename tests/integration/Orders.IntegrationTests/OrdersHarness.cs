using System.Globalization;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Teck.Cloud.Commerce.Contracts;
using Teck.Cloud.Commerce.Orders.Host.Workers;
using OrdersHostApi = Teck.Cloud.Commerce.Orders.Host.OrdersHost;

namespace Orders.IntegrationTests;

/// <summary>Runs only the real Orders host with disposable dependencies and a typed Licensing boundary.</summary>
/// <param name="keycloak">The shared disposable identity provider.</param>
/// <param name="suite">Optional servers for private per-test databases, cache and queues.</param>
/// <param name="clock">Optional fixed application clock for deterministic discovery assertions.</param>
/// <param name="backgroundWorkers">Whether the placement probe worker scans on its normal short interval.</param>
/// <param name="configureServices">Optional isolated test hook applied after the fixture's foundational service setup.</param>
internal sealed class OrdersHarness(
    CommerceKeycloakFixture keycloak,
    OrdersDatabaseFixture? suite,
    TimeProvider? clock,
    bool backgroundWorkers = true,
    Action<IServiceCollection>? configureServices = null) : IAsyncDisposable
{
    private readonly bool _backgroundWorkers = backgroundWorkers;
    private readonly TimeProvider? _clock = clock;
    private readonly Action<IServiceCollection>? _configureServices = configureServices;
    private readonly ProviderWorkStartFence _providerWorkFence = new();
    private OwnedLoopbackListener? _grpc;
    private OwnedLoopbackListener? _http;
    private OrdersLicensingServer? _licensing;
    private CommerceHost? _orders;
    private bool _disposed;

    internal CommerceKeycloakFixture Keycloak { get; } = keycloak;

    internal CommercePostgresFixture Postgres { get; } = suite is null ? new(provisionDedicatedStandby: false, ordersOnly: true) : new(suite.Template);

    internal CommerceRabbitMqFixture Rabbit { get; } = suite?.Rabbit.CreateVirtualHost() ?? new();

    internal CommerceRedisFixture Redis { get; } = suite?.Redis.CreateDatabase() ?? new();

    internal StripeProviderFixture Stripe { get; } = new();

    internal OrdersLicenseScript Licenses { get; } = new();

    internal string DesiredQueue { get; } = "orders-fixture-desired-" + Guid.NewGuid().ToString("N");

    internal OrdersStoreObserver Store { get; } = new();

    internal HostLogCapture OrdersLogs { get; } = new();

    internal Uri OrdersAddress => OrdersBind.Address;

    internal Uri OrdersHttpAddress => HttpBind.Address;

    internal Uri LicensingAddress => (_licensing ?? throw new InvalidOperationException("Licensing listener has not started.")).Address;

    internal OwnedLoopbackListener OrdersBind => _grpc ?? throw new InvalidOperationException("Orders gRPC is not bound.");

    internal CommerceHost Orders => _orders ?? throw new InvalidOperationException("Orders has not started.");

    private OwnedLoopbackListener HttpBind => _http ?? throw new InvalidOperationException("Orders HTTP is not bound.");

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        return CommerceFixtureCleanup.DisposeAsync(_orders, _licensing, _http, _grpc, Stripe, Redis, Rabbit, Postgres);
    }

    internal static Task<OrdersHarness> StartAsync(
        CommerceKeycloakFixture keycloak,
        CancellationToken cancellationToken,
        OrdersDatabaseFixture? suite = null,
        bool backgroundWorkers = true,
        Action<IServiceCollection>? configureServices = null) =>
        StartCoreAsync(keycloak, suite, clock: null, backgroundWorkers, configureServices, cancellationToken);

    internal static Task<OrdersHarness> StartWithClockAsync(
        CommerceKeycloakFixture keycloak,
        TimeProvider clock,
        CancellationToken cancellationToken,
        OrdersDatabaseFixture? suite = null,
        bool backgroundWorkers = true,
        Action<IServiceCollection>? configureServices = null) =>
        StartCoreAsync(keycloak, suite, clock, backgroundWorkers, configureServices, cancellationToken);

    internal static Task MigrateAsync(CommercePostgresFixture postgres, CancellationToken cancellationToken) => OrdersHostApi.MigrateAsync(
        [
            "--migrate",
            CommerceTestConfiguration.Argument("ConnectionStrings:orders", postgres.Orders.ConnectionString),
            CommerceTestConfiguration.Argument("CommerceOrders:MessagingSchema", CommerceTestConfiguration.OrdersMessagingSchema),
        ],
        cancellationToken);

    internal Task MigrateOrdersAsync(CancellationToken cancellationToken) => MigrateAsync(Postgres, cancellationToken);

    internal string[] Arguments(string? ordersReadConnection = null) =>
    [
        .. CommerceTestConfiguration.Orders(
            Keycloak, Postgres, Rabbit, Redis, Stripe, OrdersAddress, OrdersHttpAddress, LicensingAddress, ordersReadConnection),
        CommerceTestConfiguration.Argument(
            "CommerceOrders:Probe:ScanIntervalSeconds",
            (_backgroundWorkers ? 1 : 3600).ToString(CultureInfo.InvariantCulture)),
    ];

    internal CommerceHttp Http() => new(OrdersHttpAddress);

    internal GrpcChannel Grpc() => GrpcChannel.ForAddress(OrdersAddress);

    internal async Task<HttpBearer> CustomerTokenAsync(CustomerAccount account, CancellationToken cancellationToken)
    {
        var login = await Keycloak.CustomerTokenAsync(account, cancellationToken).ConfigureAwait(false);
        return new HttpBearer(ct => CustomerOrdersTokenAsync(login.AccessToken, account, ct));
    }

    internal async Task<HttpBearer> AdminTokenAsync(StaffAccount account, CancellationToken cancellationToken)
    {
        var login = await Keycloak.StaffTokenAsync(account, cancellationToken).ConfigureAwait(false);
        return new HttpBearer(ct => AdminOrdersTokenAsync(login, ct));
    }

    internal Task<string> CustomerOrdersTokenAsync(string token, CustomerAccount account, CancellationToken cancellationToken) =>
        OrdersFlow.CustomerOrdersTokenAsync(Keycloak, token, account.TenantId == Keycloak.TenantOneId ? Keycloak.TenantOneAlias : Keycloak.TenantTwoAlias, cancellationToken);

    internal Task<string> AdminOrdersTokenAsync(string token, CancellationToken cancellationToken) =>
        OrdersFlow.AdminOrdersTokenAsync(Keycloak, token, cancellationToken);

    internal Task<string> LicensingWorkloadTokenAsync(CancellationToken cancellationToken) =>
        OrdersFlow.ClientCredentialsTokenAsync(Keycloak, Keycloak.LicensingWorkloadClientId, Keycloak.InternalClientSecret, CommerceAuth.OrdersGrpcAudience, cancellationToken);

    internal Task RestartOrdersAsync(CancellationToken cancellationToken) => Orders.RestartAsync(cancellationToken);

    internal Task RestartOrdersAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        Orders.RestartAsync([.. arguments], cancellationToken);

    internal Task RestartOrdersWithArgumentsAsync(IEnumerable<string> additionalArguments, CancellationToken cancellationToken) =>
        Orders.RestartAsync([.. Arguments(), .. additionalArguments], cancellationToken);

    internal Task RestartOrdersWithReadConnectionAsync(string? connection, CancellationToken cancellationToken) =>
        Orders.RestartAsync(Arguments(connection), cancellationToken);

    internal Task StopOrdersAsync(CancellationToken cancellationToken) => Orders.StopAsync(cancellationToken);

    internal Task StartOrdersAsync(CancellationToken cancellationToken) => Orders.StartAsync(cancellationToken);

    internal void HoldProviderWork() => _providerWorkFence.Hold();

    internal void ReleaseProviderWork() => _providerWorkFence.Release();

    internal Task<CommerceHost> StartAuxiliaryOrdersHostAsync(
        CancellationToken cancellationToken,
        int providerScanSeconds = 3600,
        int providerRetrySeconds = 300) => CommerceHost.StartAuxiliaryOrdersAsync(
        Build,
        (grpc, http) =>
        [
            .. CommerceTestConfiguration.Orders(Keycloak, Postgres, Rabbit, Redis, Stripe, grpc, http, LicensingAddress),
            "--CommerceOrders:ProviderWork:ScanIntervalSeconds=" + providerScanSeconds.ToString(CultureInfo.InvariantCulture),
            "--CommerceOrders:ProviderWork:RetrySeconds=" + providerRetrySeconds.ToString(CultureInfo.InvariantCulture),
        ],
        cancellationToken);

    private static async Task<OrdersHarness> StartCoreAsync(
        CommerceKeycloakFixture keycloak,
        OrdersDatabaseFixture? suite,
        TimeProvider? clock,
        bool backgroundWorkers,
        Action<IServiceCollection>? configureServices,
        CancellationToken cancellationToken)
    {
        var harness = new OrdersHarness(keycloak, suite, clock, backgroundWorkers, configureServices);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.WhenAll(
                harness.Postgres.InitializeAsync().AsTask(),
                harness.Redis.InitializeAsync().AsTask(),
                harness.Rabbit.InitializeAsync().AsTask(),
                harness.Stripe.InitializeAsync().AsTask()).ConfigureAwait(false);
            if (suite is null)
            {
                await harness.MigrateOrdersAsync(cancellationToken).ConfigureAwait(false);
            }

            harness._grpc = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
            harness._http = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
            harness._licensing = await OrdersLicensingServer.StartAsync(harness.Licenses, cancellationToken).ConfigureAwait(false);
            harness._orders = await CommerceHost.StartAsync(
                args => harness.Build(args, harness.OrdersBind, harness.HttpBind),
                harness.Arguments(),
                harness.OrdersHttpAddress,
                harness.OrdersAddress,
                cancellationToken).ConfigureAwait(false);
            await OrdersLicenseDelivery.BindAsync(harness, cancellationToken).ConfigureAwait(false);
            return harness;
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, harness).ConfigureAwait(false);
            throw;
        }
    }

    private WebApplication Build(string[] args, OwnedLoopbackListener grpc, OwnedLoopbackListener http)
    {
        _ = OrdersLogs.BeginStart();
        return OrdersHostApi.Build(args, services =>
        {
            OwnedLoopbackListener.Attach(services, grpc, http);
            _ = services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging => logging
                .SetMinimumLevel(LogLevel.Information)
                .AddProvider(OrdersLogs)));
            Store.Attach(services);
            _configureServices?.Invoke(services);
            if (_clock is not null)
            {
                _ = services.AddSingleton<TimeProvider>(_clock);
            }

            if (_providerWorkFence.IsHeld)
            {
                var registered = services.SingleOrDefault(descriptor =>
                    descriptor.ServiceType == typeof(IHostedService)
                    && descriptor.ImplementationType == typeof(ProviderReconciliationWorker));
                if (registered is not null)
                {
                    _ = services.Remove(registered);
                }

                _ = services.AddSingleton<IHostedService>(provider => new GatedProviderReconciliationWorker(provider, _providerWorkFence));
            }
        });
    }

    private sealed class ProviderWorkStartFence
    {
        private readonly Lock _sync = new();
        private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _held;

        internal bool IsHeld
        {
            get
            {
                lock (_sync)
                {
                    return _held;
                }
            }
        }

        internal void Hold()
        {
            lock (_sync)
            {
                if (_held)
                {
                    return;
                }

                _held = true;
                _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        internal void Release()
        {
            TaskCompletionSource released;
            lock (_sync)
            {
                _held = false;
                released = _released;
            }

            _ = released.TrySetResult();
        }

        internal Task WaitForReleaseAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource released;
            lock (_sync)
            {
                if (!_held)
                {
                    return Task.CompletedTask;
                }

                released = _released;
            }

            return released.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class GatedProviderReconciliationWorker(
        IServiceProvider services,
        ProviderWorkStartFence fence) : BackgroundService
    {
        private readonly Lock _sync = new();
        private ProviderReconciliationWorker? _inner;

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            ProviderReconciliationWorker? inner;
            lock (_sync)
            {
                inner = _inner;
            }

            if (inner is not null)
            {
                await inner.StopAsync(cancellationToken).ConfigureAwait(false);
            }

            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await fence.WaitForReleaseAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            var inner = ActivatorUtilities.CreateInstance<ProviderReconciliationWorker>(services);
            lock (_sync)
            {
                _inner = inner;
            }

            await inner.StartAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Host shutdown.
            }
        }
    }
}
