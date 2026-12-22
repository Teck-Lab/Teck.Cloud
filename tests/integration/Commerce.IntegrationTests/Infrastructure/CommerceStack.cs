using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using SharedKernel.Core.MultiTenancy;
using AdminGatewayHostApi = Teck.Cloud.Commerce.AdminGateway.Host.AdminGatewayHost;
using CustomerGatewayHostApi = Teck.Cloud.Commerce.CustomerGateway.Host.CustomerGatewayHost;
using LicensingHostApi = Teck.Cloud.Commerce.Licensing.Host.LicensingHost;
using OrdersHostApi = Teck.Cloud.Commerce.Orders.Host.OrdersHost;

namespace Commerce.IntegrationTests.Infrastructure;

/// <summary>The real commerce topology: PostgreSQL, RabbitMQ, Keycloak, Stripe shape and four hosts.</summary>
internal sealed class CommerceStack : IAsyncDisposable
{
    private CommerceHost? _orders;
    private CommerceHost? _licensing;
    private CommerceHost? _customerGatewayHost;
    private CommerceHost? _adminGatewayHost;
    private OwnedLoopbackListener? _ordersBind;
    private OwnedLoopbackListener? _ordersHttpBind;
    private OwnedLoopbackListener? _licensingBind;
    private bool _disposed;

    private CommerceStack(
        CommerceKeycloakFixture keycloak,
        PrivateRpcDataAccessWitness? dataAccessWitness,
        ITenantDirectory? tenantDirectoryOverride)
    {
        Keycloak = keycloak;
        DataAccessWitness = dataAccessWitness;
        TenantDirectoryOverride = tenantDirectoryOverride;
        Postgres = new CommercePostgresFixture();
        Rabbit = new CommerceRabbitMqFixture();
        Redis = new CommerceRedisFixture();
        Stripe = new StripeProviderFixture();
    }

    internal CommerceKeycloakFixture Keycloak { get; }

    internal PrivateRpcDataAccessWitness? DataAccessWitness { get; }

    internal ITenantDirectory? TenantDirectoryOverride { get; }

    internal CommercePostgresFixture Postgres { get; }

    internal CommerceRabbitMqFixture Rabbit { get; }

    internal CommerceRedisFixture Redis { get; }

    internal StripeProviderFixture Stripe { get; }

    internal CommerceKeyRing KeyRing { get; } = new();

    internal CommerceStoreReadObserver OrdersStoreReads { get; } = new();

    internal CommerceStoreReadObserver LicensingStoreReads { get; } = new();

    internal HostLogCapture OrdersLogs { get; } = new();

    internal HostLogCapture LicensingLogs { get; } = new();

    internal Uri OrdersAddress { get; private set; } = null!;

    internal Uri OrdersHttpAddress { get; private set; } = null!;

    internal Uri LicensingAddress { get; private set; } = null!;

    internal Uri CustomerGatewayAddress => _customerGatewayHost?.HttpAddress ?? throw new InvalidOperationException("The customer gateway has not started.");

    internal Uri AdminGatewayAddress => _adminGatewayHost?.HttpAddress ?? throw new InvalidOperationException("The admin gateway has not started.");

    internal OwnedLoopbackListener OrdersBind => _ordersBind ?? throw new InvalidOperationException("The Orders gRPC listener is not owned.");

    internal OwnedLoopbackListener LicensingBind => _licensingBind ?? throw new InvalidOperationException("The Licensing listener is not owned.");

    internal CommerceHost Orders => _orders ?? throw new InvalidOperationException("Orders is not running.");

    internal CommerceHost Licensing => _licensing ?? throw new InvalidOperationException("Licensing is not running.");

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        return CommerceFixtureCleanup.DisposeAsync(
            _adminGatewayHost,
            _customerGatewayHost,
            _licensing,
            _orders,
            _licensingBind,
            _ordersHttpBind,
            _ordersBind,
            Stripe,
            Redis,
            Rabbit,
            Postgres);
    }

    /// <summary>Starts only the disposable dependencies and reserves listener addresses; no host runs.</summary>
    /// <param name="keycloak">The shared disposable identity provider.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The stack whose <see cref="CommerceTestConfiguration"/> arguments address the same dependencies.</returns>
    internal static Task<CommerceStack> StartDependenciesAsync(CommerceKeycloakFixture keycloak, CancellationToken cancellationToken) =>
        StartDependencyFixturesAsync(keycloak, cancellationToken);

    internal static async Task<CommerceStack> StartAsync(
        CommerceKeycloakFixture keycloak,
        CancellationToken cancellationToken,
        PrivateRpcDataAccessWitness? dataAccessWitness = null,
        ITenantDirectory? tenantDirectoryOverride = null)
    {
        var stack = new CommerceStack(keycloak, dataAccessWitness, tenantDirectoryOverride);
        try
        {
            await stack.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return stack;
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, stack).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task ProvisionStoresAsync(CancellationToken cancellationToken)
    {
        await MigrateOrdersAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        await LicensingHostApi.MigrateAsync([
            "--migrate",
            CommerceTestConfiguration.Argument("ConnectionStrings:LicensingWrite", Postgres.Licensing.ConnectionString),
        ]).ConfigureAwait(false);
    }

    internal Task MigrateOrdersAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return OrdersHostApi.MigrateAsync([
            "--migrate",
            CommerceTestConfiguration.Argument("ConnectionStrings:orders", Postgres.Orders.ConnectionString),
            CommerceTestConfiguration.Argument("CommerceOrders:MessagingSchema", CommerceTestConfiguration.OrdersMessagingSchema),
        ]);
    }

    internal Task RestartOrdersAsync(CancellationToken cancellationToken) =>
        _orders is null
            ? throw new InvalidOperationException("Orders is not running.")
            : _orders.RestartAsync(cancellationToken);

    /// <summary>Restarts Orders with an explicit read connection; null restores the ordinary same-database read.</summary>
    /// <param name="ordersReadConnection">The orders-read connection string, or null for the write database.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The restart task.</returns>
    /// <exception cref="InvalidOperationException">Orders is not running.</exception>
    internal Task RestartOrdersWithReadConnectionAsync(string? ordersReadConnection, CancellationToken cancellationToken) =>
        _orders is null
            ? throw new InvalidOperationException("Orders is not running.")
            : _orders.RestartAsync(
                CommerceTestConfiguration.Orders(
                    Keycloak,
                    Postgres,
                    Rabbit,
                    Redis,
                    Stripe,
                    OrdersAddress,
                    OrdersHttpAddress,
                    LicensingAddress,
                    ordersReadConnection),
                cancellationToken);

    /// <summary>Restarts Orders with an explicit provider work lease and ambiguity cutoff.</summary>
    /// <param name="leaseSeconds">The provider work lease duration in seconds.</param>
    /// <param name="ambiguityHours">The configured create ambiguity window in hours.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The restart task.</returns>
    /// <exception cref="InvalidOperationException">Orders is not running.</exception>
    internal Task RestartOrdersWithProviderWorkAsync(
        int leaseSeconds,
        int ambiguityHours,
        CancellationToken cancellationToken)
    {
        var orders = _orders ?? throw new InvalidOperationException("Orders is not running.");
        return orders.RestartAsync(
            [
                .. CommerceTestConfiguration.Orders(
                    Keycloak,
                    Postgres,
                    Rabbit,
                    Redis,
                    Stripe,
                    OrdersAddress,
                    OrdersHttpAddress,
                    LicensingAddress),
                "--CommerceOrders:ProviderWork:LeaseSeconds=" + leaseSeconds.ToString(CultureInfo.InvariantCulture),
                "--CommerceOrders:ProviderWork:AmbiguityHours=" + ambiguityHours.ToString(CultureInfo.InvariantCulture),
            ],
            cancellationToken);
    }

    /// <summary>Restarts Orders with the standard provider work settings after a test override.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The restart task.</returns>
    /// <exception cref="InvalidOperationException">Orders is not running.</exception>
    internal Task RestartOrdersWithStandardWorkAsync(CancellationToken cancellationToken) =>
        _orders is null
            ? throw new InvalidOperationException("Orders is not running.")
            : _orders.RestartAsync(
                CommerceTestConfiguration.Orders(
                    Keycloak,
                    Postgres,
                    Rabbit,
                    Redis,
                    Stripe,
                    OrdersAddress,
                    OrdersHttpAddress,
                    LicensingAddress),
                cancellationToken);

    /// <summary>Stops only the Orders process; dependencies, Licensing and committed grants stay up.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The stop task.</returns>
    internal Task StopOrdersAsync(CancellationToken cancellationToken) => Orders.StopAsync(cancellationToken);

    /// <summary>Restarts the stopped Orders process against the same stores and listeners.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The start task.</returns>
    internal Task StartOrdersAsync(CancellationToken cancellationToken) => Orders.StartAsync(cancellationToken);

    internal Task RestartLicensingWithKeyRingAsync(
        string activeKeyId,
        IReadOnlyList<(string Key, string Value)> keyRing,
        CancellationToken cancellationToken) =>
        _licensing is null
            ? throw new InvalidOperationException("Licensing is not running.")
            : _licensing.RestartAsync(LicensingArgs(activeKeyId, keyRing), cancellationToken);

    internal Task RotateLicensingToK2Async(CancellationToken cancellationToken) =>
        RestartLicensingWithKeyRingAsync("K2", KeyRing.RotatedToK2(), cancellationToken);

    internal Task RemoveK1VerificationKeyAsync(CancellationToken cancellationToken) =>
        RestartLicensingWithKeyRingAsync("K2", KeyRing.K2Only(), cancellationToken);

    /// <summary>Starts an auxiliary Orders host whose built-in worker is effectively paused.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <param name="providerScanSeconds">Provider reconciliation scan interval.</param>
    /// <param name="providerRetrySeconds">Provider reconciliation retry interval.</param>
    /// <returns>The auxiliary host.</returns>
    internal Task<CommerceHost> StartAuxiliaryOrdersHostAsync(
        CancellationToken cancellationToken,
        int providerScanSeconds = 3600,
        int providerRetrySeconds = 300) =>
        CommerceHost.StartAuxiliaryOrdersAsync(
            BuildOrdersHost,
            (grpc, http) =>
            [
                .. CommerceTestConfiguration.Orders(Keycloak, Postgres, Rabbit, Redis, Stripe, grpc, http, LicensingAddress),
                "--CommerceOrders:ProviderWork:ScanIntervalSeconds=" + providerScanSeconds.ToString(CultureInfo.InvariantCulture),
                "--CommerceOrders:ProviderWork:RetrySeconds=" + providerRetrySeconds.ToString(CultureInfo.InvariantCulture),
            ],
            cancellationToken);

    /// <summary>Starts the real Orders host with the same arguments as the full stack.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <param name="runtimeConnection">Optional restricted login for the initial start and its restarts.</param>
    /// <returns>The start task.</returns>
    /// <exception cref="InvalidOperationException">The Orders listener pair is not owned.</exception>
    internal async Task StartOrdersHostAsync(CancellationToken cancellationToken, string? runtimeConnection = null)
    {
        if (_orders is not null)
        {
            await _orders.StartAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var grpc = OrdersBind;
        var http = _ordersHttpBind ?? throw new InvalidOperationException("The Orders HTTP listener is not owned.");
        try
        {
            _orders = await CommerceHost.StartAsync(
                args => BuildOrdersHost(args, grpc, http),
                CommerceTestConfiguration.Orders(Keycloak, Postgres, Rabbit, Redis, Stripe, OrdersAddress, OrdersHttpAddress, LicensingAddress, runtimeConnection: runtimeConnection),
                OrdersHttpAddress,
                OrdersAddress,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _ordersBind = null;
            _ordersHttpBind = null;
            await CommerceFixtureCleanup.AfterFailureAsync(failure, http, grpc).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Starts the real Licensing host with the same arguments as the full stack.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <param name="runtimeConnection">Optional restricted login for the initial start and its restarts.</param>
    /// <returns>The start task.</returns>
    internal async Task StartLicensingHostAsync(CancellationToken cancellationToken, string? runtimeConnection = null)
    {
        if (_licensing is not null)
        {
            await _licensing.StartAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var bind = LicensingBind;
        try
        {
            _licensing = await CommerceHost.StartAsync(
                args => BuildLicensingHost(args, bind),
                LicensingArgs("K1", KeyRing.Initial(), runtimeConnection),
                httpAddress: null,
                grpcAddress: LicensingAddress,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _licensingBind = null;
            await CommerceFixtureCleanup.AfterFailureAsync(failure, bind).ConfigureAwait(false);
            throw;
        }
    }

    private static void AttachLogCapture(IServiceCollection services, HostLogCapture capture)
    {
        // Foundation Serilog does not forward events to Microsoft logging providers.
        _ = services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging => logging
            .SetMinimumLevel(LogLevel.Information)
            .AddProvider(capture)));
    }

    private static async Task<CommerceStack> StartDependencyFixturesAsync(
        CommerceKeycloakFixture keycloak, CancellationToken cancellationToken)
    {
        var stack = new CommerceStack(keycloak, dataAccessWitness: null, tenantDirectoryOverride: null);
        try
        {
            await stack.InitializeDependenciesAsync(cancellationToken).ConfigureAwait(false);
            await stack.BindListenersAsync(cancellationToken).ConfigureAwait(false);
            return stack;
        }
        catch (Exception failure)
        {
            await CommerceFixtureCleanup.AfterFailureAsync(failure, stack).ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeDependenciesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Task.WhenAll settles every start before failure observation so rollback never leaves an unobserved starter.
        await Task.WhenAll(
            Postgres.InitializeAsync().AsTask(),
            Rabbit.InitializeAsync().AsTask(),
            Redis.InitializeAsync().AsTask(),
            Stripe.InitializeAsync().AsTask()).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task BindListenersAsync(CancellationToken cancellationToken)
    {
        _ordersBind = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
        OrdersAddress = _ordersBind.Address;
        _ordersHttpBind = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
        OrdersHttpAddress = _ordersHttpBind.Address;
        _licensingBind = await OwnedLoopbackListener.AllocateAsync(cancellationToken).ConfigureAwait(false);
        LicensingAddress = _licensingBind.Address;
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await InitializeDependenciesAsync(cancellationToken).ConfigureAwait(false);
        await ProvisionStoresAsync(cancellationToken).ConfigureAwait(false);
        await BindListenersAsync(cancellationToken).ConfigureAwait(false);
        await StartOrdersHostAsync(cancellationToken).ConfigureAwait(false);
        await StartLicensingHostAsync(cancellationToken).ConfigureAwait(false);
        _customerGatewayHost = await CommerceHost.StartAsync(
            static args => CustomerGatewayHostApi.Build(args, CommerceEdgeTls.Configure),
            CommerceTestConfiguration.CustomerGateway(Keycloak, OrdersHttpAddress),
            httpAddress: null,
            grpcAddress: null,
            cancellationToken).ConfigureAwait(false);
        _adminGatewayHost = await CommerceHost.StartAsync(
            static args => AdminGatewayHostApi.Build(args, CommerceEdgeTls.Configure),
            CommerceTestConfiguration.AdminGateway(Keycloak, OrdersHttpAddress),
            httpAddress: null,
            grpcAddress: null,
            cancellationToken).ConfigureAwait(false);
    }

    private WebApplication BuildOrdersHost(string[] args, OwnedLoopbackListener grpc, OwnedLoopbackListener http)
    {
        _ = OrdersLogs.BeginStart();
        return OrdersHostApi.Build(args, services =>
        {
            OwnedLoopbackListener.Attach(services, grpc, http);
            AttachLogCapture(services, OrdersLogs);
            CommerceStoreReadObserver.AttachOrders(services, OrdersStoreReads);
            if (DataAccessWitness is not null)
            {
                PrivateRpcDataAccessWitness.Attach(services, DataAccessWitness);
            }

            if (TenantDirectoryOverride is not null)
            {
                _ = services.RemoveAll<ITenantDirectory>();
                _ = services.AddSingleton(TenantDirectoryOverride);
            }
        });
    }

    private WebApplication BuildLicensingHost(string[] args, OwnedLoopbackListener bind)
    {
        _ = LicensingLogs.BeginStart();
        return LicensingHostApi.Build(args, services =>
        {
            OwnedLoopbackListener.Attach(services, bind);
            AttachLogCapture(services, LicensingLogs);
            CommerceStoreReadObserver.AttachLicensing(services, LicensingStoreReads);
            if (DataAccessWitness is not null)
            {
                PrivateRpcDataAccessWitness.Attach(services, DataAccessWitness);
            }

            if (TenantDirectoryOverride is not null)
            {
                _ = services.RemoveAll<ITenantDirectory>();
                _ = services.AddSingleton(TenantDirectoryOverride);
            }
        });
    }

    private string[] LicensingArgs(string activeKeyId, IReadOnlyList<(string Key, string Value)> keyRing, string? runtimeConnection = null) =>
        CommerceTestConfiguration.Licensing(Keycloak, Postgres, Rabbit, Redis, LicensingAddress, OrdersAddress, activeKeyId, keyRing, runtimeConnection);
}
