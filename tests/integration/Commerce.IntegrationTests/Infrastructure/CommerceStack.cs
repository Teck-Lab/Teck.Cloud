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
        OrdersAddress = FreePort.Http(FreePort.Next());
        OrdersHttpAddress = FreePort.Http(FreePort.Next());
        LicensingAddress = FreePort.Http(FreePort.Next());
        CustomerGatewayAddress = FreePort.Http(FreePort.Next());
        AdminGatewayAddress = FreePort.Http(FreePort.Next());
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

    internal Uri OrdersAddress { get; }

    internal Uri OrdersHttpAddress { get; }

    internal Uri LicensingAddress { get; }

    internal Uri CustomerGatewayAddress { get; }

    internal Uri AdminGatewayAddress { get; }

    internal CommerceHost Orders => _orders ?? throw new InvalidOperationException("Orders is not running.");

    internal CommerceHost Licensing => _licensing ?? throw new InvalidOperationException("Licensing is not running.");

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_adminGatewayHost is not null)
        {
            await _adminGatewayHost.DisposeAsync().ConfigureAwait(false);
        }

        if (_customerGatewayHost is not null)
        {
            await _customerGatewayHost.DisposeAsync().ConfigureAwait(false);
        }

        if (_licensing is not null)
        {
            await _licensing.DisposeAsync().ConfigureAwait(false);
        }

        if (_orders is not null)
        {
            await _orders.DisposeAsync().ConfigureAwait(false);
        }

        await Stripe.DisposeAsync().ConfigureAwait(false);
        await Redis.DisposeAsync().ConfigureAwait(false);
        await Rabbit.DisposeAsync().ConfigureAwait(false);
        await Postgres.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Starts only the disposable dependencies and reserves listener addresses; no host runs.</summary>
    /// <param name="keycloak">The shared disposable identity provider.</param>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The stack whose <see cref="CommerceTestConfiguration"/> arguments address the same dependencies.</returns>
    internal static async Task<CommerceStack> StartDependenciesAsync(CommerceKeycloakFixture keycloak, CancellationToken cancellationToken)
    {
        var stack = new CommerceStack(keycloak, dataAccessWitness: null, tenantDirectoryOverride: null);
        try
        {
            await stack.InitializeDependenciesAsync(cancellationToken).ConfigureAwait(false);
            return stack;
        }
        catch
        {
            await stack.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<CommerceStack> StartAsync(
        CommerceKeycloakFixture keycloak,
        CancellationToken cancellationToken,
        PrivateRpcDataAccessWitness? dataAccessWitness = null,
        ITenantDirectory? tenantDirectoryOverride = null)
    {
        var stack = new CommerceStack(keycloak, dataAccessWitness, tenantDirectoryOverride);
        await stack.InitializeAsync(cancellationToken).ConfigureAwait(false);
        return stack;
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
        int providerRetrySeconds = 300)
    {
        var grpc = FreePort.Http(FreePort.Next());
        var http = FreePort.Http(FreePort.Next());
        var args = CommerceTestConfiguration.Orders(Keycloak, Postgres, Rabbit, Redis, Stripe, grpc, http, LicensingAddress)
            .Append("--CommerceOrders:ProviderWork:ScanIntervalSeconds=" + providerScanSeconds.ToString(CultureInfo.InvariantCulture))
            .Append("--CommerceOrders:ProviderWork:RetrySeconds=" + providerRetrySeconds.ToString(CultureInfo.InvariantCulture))
            .ToArray();
        return CommerceHost.StartAsync(BuildOrdersHost, args, http, grpc, cancellationToken);
    }

    /// <summary>Starts the real Orders host with the same arguments as the full stack.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The start task.</returns>
    internal async Task StartOrdersHostAsync(CancellationToken cancellationToken)
    {
        _orders = await CommerceHost.StartAsync(
            BuildOrdersHost,
            CommerceTestConfiguration.Orders(Keycloak, Postgres, Rabbit, Redis, Stripe, OrdersAddress, OrdersHttpAddress, LicensingAddress),
            OrdersHttpAddress,
            OrdersAddress,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts the real Licensing host with the same arguments as the full stack.</summary>
    /// <param name="cancellationToken">Operation cancellation.</param>
    /// <returns>The start task.</returns>
    internal async Task StartLicensingHostAsync(CancellationToken cancellationToken)
    {
        _licensing = await CommerceHost.StartAsync(
            BuildLicensingHost,
            LicensingArgs("K1", KeyRing.Initial()),
            httpAddress: null,
            grpcAddress: LicensingAddress,
            cancellationToken).ConfigureAwait(false);
    }

    private static void AttachLogCapture(IServiceCollection services, HostLogCapture capture)
    {
        // Foundation Serilog does not forward events to Microsoft logging providers.
        _ = services.AddSingleton<ILoggerFactory>(_ => LoggerFactory.Create(logging => logging
            .SetMinimumLevel(LogLevel.Information)
            .AddProvider(capture)));
    }

    private Task InitializeDependenciesAsync(CancellationToken cancellationToken) =>
        Task.WhenAll(
            Postgres.InitializeAsync().AsTask(),
            Rabbit.InitializeAsync().AsTask(),
            Redis.InitializeAsync().AsTask(),
            Stripe.InitializeAsync().AsTask()).WaitAsync(cancellationToken);

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await InitializeDependenciesAsync(cancellationToken).ConfigureAwait(false);
            await StartOrdersHostAsync(cancellationToken).ConfigureAwait(false);
            await StartLicensingHostAsync(cancellationToken).ConfigureAwait(false);
            _customerGatewayHost = await CommerceHost.StartAsync(
                CustomerGatewayHostApi.Build,
                CommerceTestConfiguration.CustomerGateway(Keycloak, CustomerGatewayAddress, OrdersHttpAddress),
                httpAddress: CustomerGatewayAddress,
                grpcAddress: null,
                cancellationToken).ConfigureAwait(false);
            _adminGatewayHost = await CommerceHost.StartAsync(
                AdminGatewayHostApi.Build,
                CommerceTestConfiguration.AdminGateway(Keycloak, AdminGatewayAddress, OrdersHttpAddress),
                httpAddress: AdminGatewayAddress,
                grpcAddress: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private WebApplication BuildOrdersHost(string[] args)
    {
        _ = OrdersLogs.BeginStart();
        return OrdersHostApi.Build(args, services =>
        {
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

    private WebApplication BuildLicensingHost(string[] args)
    {
        _ = LicensingLogs.BeginStart();
        return LicensingHostApi.Build(args, services =>
        {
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

    private string[] LicensingArgs(string activeKeyId, IReadOnlyList<(string Key, string Value)> keyRing) =>
        CommerceTestConfiguration.Licensing(Keycloak, Postgres, Rabbit, Redis, LicensingAddress, OrdersAddress, activeKeyId, keyRing);
}
